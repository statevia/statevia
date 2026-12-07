using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Limits;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition.Validation;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Application.Actions;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

public sealed partial class DefinitionServiceTests
{
    private static readonly Guid TestPrincipalId = Guid.Parse("11111111-1111-4111-8111-111111111111");

    private static DefinitionService CreateDefinitionService(
        IDbContextFactory<CoreDbContext> dbFactory,
        StubDisplayIdService display,
        IDefinitionCompilerService compiler,
        IDefinitionRepository definitionsRepo,
        IIdGenerator idGen,
        DefinitionServiceTestOverrides? overrides = null)
    {
        var executor = new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(dbFactory));
        var projectRepo = new ProjectRepository(new DefaultIdGenerator());
        return new DefinitionService(
            display,
            compiler,
            definitionsRepo,
            projectRepo,
            overrides?.ProjectAuth ?? new AllowAllProjectAuthorizationService(),
            overrides?.TenantAccessor ?? new FixedTenantContextAccessor(
                TestTenantIds.DefaultContext with { PrincipalId = TestPrincipalId }),
            overrides?.RuntimeAuth ?? new AllowAllRuntimePermissionAuthorization(),
            idGen,
            executor,
            overrides?.ResourceGrants ?? new PrincipalResourceGrantAuthorization(
                new EmptyPrincipalResourceGrantStore(),
                overrides?.TenantAccessor ?? new FixedTenantContextAccessor(
                    TestTenantIds.DefaultContext with { PrincipalId = TestPrincipalId }),
                new MissingPrincipalDataAccess()),
            new ExecutionSummaryRepository(),
            new FixedAuditContext(),
            new AuditRecordWriter(new DefaultIdGenerator()),
            new TenantResourceLimitGuard(overrides?.Limits ?? new FixedTenantLimitResolver()));
    }

    /// <summary>定義サービスのテストで差し替える認可。</summary>
    private sealed record DefinitionServiceTestOverrides
    {
        /// <summary>Project 認可。未指定時は常に許可する。</summary>
        public IProjectAuthorizationService? ProjectAuth { get; init; }

        /// <summary>テナント文脈。未指定時は既定テナント。</summary>
        public ITenantContextAccessor? TenantAccessor { get; init; }

        /// <summary>実行権限。未指定時は常に許可する。</summary>
        public IRuntimePermissionAuthorization? RuntimeAuth { get; init; }

        /// <summary>実行リソース許可。未指定時は追加制限なし。</summary>
        public PrincipalResourceGrantAuthorization? ResourceGrants { get; init; }

        /// <summary>テナント上限の解決。未指定時は上書きの無い既定（定義は 2,000）。</summary>
        public ITenantLimitResolver? Limits { get; init; }
    }

    private static async Task<Guid> SeedDefaultTenantAndProjectAsync(DbContextOptions<CoreDbContext> options)
    {
        await using var ctx = new CoreDbContext(options);
        if (!await ctx.Tenants.AnyAsync().ConfigureAwait(false))
        {
            var now = DateTime.UtcNow;
            ctx.Tenants.Add(new TenantRow
            {
                TenantId = TestTenantIds.DefaultTenantId,
                TenantKey = "default",
                DisplayName = "Default",
                Lifecycle = TenantLifecycle.Active,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        var project = ProjectTestData.AddDefaultProject(ctx, TestTenantIds.DefaultTenantId, "default");
        ProjectTestData.AddPrincipal(ctx, TestTenantIds.DefaultTenantId, TestPrincipalId);
        ProjectTestData.GrantAccess(ctx, project.ProjectId, TestPrincipalId, ProjectAccessRole.Reader);
        await ctx.SaveChangesAsync().ConfigureAwait(false);
        return project.ProjectId;
    }


    private sealed class FixedIdGenerator : IIdGenerator
    {
        private readonly Guid _id;
        public FixedIdGenerator(Guid id) => _id = id;
        public Guid NewSequentialGuid() => _id;
        public Guid NewRandomGuid() => _id;
    }

    private sealed class StubCompiler : IDefinitionCompilerService
    {
        private readonly string _compiledJson;
        private readonly string? _compiledNameOverride;

        public int CallCount { get; private set; }

        public StubCompiler(string compiledJson, string? compiledNameOverride = null)
        {
            _compiledJson = compiledJson;
            _compiledNameOverride = compiledNameOverride;
        }

        public (Statevia.Core.Engine.Abstractions.CompiledWorkflowDefinition Compiled, string CompiledJson) ValidateAndCompile(
            string name,
            string yaml,
            Guid? tenantId = null)
        {
            CallCount++;
            var dummyFactory = new DummyExecutorFactory();
            return (new Statevia.Core.Engine.Abstractions.CompiledWorkflowDefinition
            {
                Name = _compiledNameOverride ?? name,
                Transitions = new Dictionary<string, IReadOnlyDictionary<string, Statevia.Core.Engine.Abstractions.TransitionTarget>>(),
                ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
                JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
                WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
                InitialState = "A",
                StateExecutorFactory = dummyFactory
            }, _compiledJson);
        }

        public CompiledWorkflowDefinition RestoreFromStoredVersion(string sourceYaml, string compiledJson) =>
            ValidateAndCompile("x", sourceYaml).Compiled;

        private sealed class DummyExecutorFactory : Statevia.Core.Engine.Abstractions.IStateExecutorFactory
        {
            public Statevia.Core.Engine.Abstractions.IStateExecutor? GetExecutor(string stateName) => null;
        }
    }

    private sealed class ThrowingCompiler : IDefinitionCompilerService
    {
        private readonly Exception _exception;

        public ThrowingCompiler(Exception exception)
        {
            _exception = exception;
        }

        public (Statevia.Core.Engine.Abstractions.CompiledWorkflowDefinition Compiled, string CompiledJson) ValidateAndCompile(
            string name,
            string yaml,
            Guid? tenantId = null)
            => throw _exception;

        public CompiledWorkflowDefinition RestoreFromStoredVersion(string sourceYaml, string compiledJson) =>
            throw _exception;
    }

    private sealed class PersistingStubDisplayIdService : StubDisplayIdService
    {
        public override Task<string> AllocateAsync(ICoreUnitOfWork uow, string kind, Guid uuid, CancellationToken ct = default)
        {
            var displayId = AllocateValue ?? "DISP-1";
            uow.GetDb().DisplayIds.Add(new DisplayIdRow
            {
                Kind = kind,
                DisplayId = displayId,
                ResourceId = uuid,
                CreatedAt = DateTime.UtcNow
            });
            return Task.FromResult(displayId);
        }
    }

    private class StubDisplayIdService : IDisplayIdService, IDisplayIdWriteService
    {
        public string? AllocateValue { get; init; }
        public Dictionary<string, Guid> ResolveMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<(string Kind, string IdOrUuid), string?> DisplayMap { get; } = [];

        public virtual Task<string> AllocateAsync(ICoreUnitOfWork uow, string kind, Guid uuid, CancellationToken ct = default)
        {
            _ = uow;
            return Task.FromResult(AllocateValue ?? "DISP-1");
        }

        public Task<Guid?> ResolveAsync(string kind, string idOrUuid, CancellationToken ct = default)
        {
            return Task.FromResult<Guid?>(ResolveMap.TryGetValue($"{kind}|{idOrUuid}", out var v) ? v : null);
        }

        public Task<string?> GetDisplayIdAsync(string kind, string idOrUuid, CancellationToken ct = default)
        {
            DisplayMap.TryGetValue((kind, idOrUuid), out var v);
            return Task.FromResult(v);
        }

        public Task<IReadOnlyDictionary<Guid, string>> GetDisplayIdsAsync(string kind, IEnumerable<Guid> resourceIds, CancellationToken ct = default)
        {
            var dict = new Dictionary<Guid, string>();
            foreach (var id in resourceIds)
                if (DisplayMap.TryGetValue((kind, id.ToString()), out var v) && v is not null)
                    dict[id] = v;
            return Task.FromResult((IReadOnlyDictionary<Guid, string>)dict);
        }
    }

    /// <summary>
    /// 定義を保存して表示用識別子を返す。
    /// </summary>
    [Fact]
    public async Task CreateAsync_PersistsWorkflowDefinition_AndReturnsDisplayId()
    {
        // Arrange
        var defGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();

        // Act
        var display = new StubDisplayIdService { AllocateValue = "DEF-DISP" };
        var compiler = new StubCompiler(compiledJson: "{\"nodes\":[]}");
        var idGen = new FixedIdGenerator(defGuid);

        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);

        var request = new CreateDefinitionRequest
        {
            Name = "my-def",
            Yaml = "workflow:\n  name: x\nstates: {}",
            ProjectId = projectId
        };

        // Assert
        var res = await sut.CreateAsync(request, CancellationToken.None);
        Assert.Equal("DEF-DISP", res.DisplayId);
        Assert.Equal(defGuid, res.ResourceId);
        Assert.Equal(projectId, res.ProjectId);

        await using var verifyDb = new CoreDbContext(inDb.Options);
        var definition = await verifyDb.Definitions.FirstOrDefaultAsync(x => x.DefinitionId == defGuid);
        var version = await verifyDb.DefinitionVersions.FirstOrDefaultAsync(x => x.DefinitionId == defGuid);
        Assert.NotNull(definition);
        Assert.NotNull(version);
        Assert.Equal("my-def", definition.Name);
        Assert.Equal(projectId, definition.ProjectId);
        Assert.Equal(1, definition.LatestVersion);
        Assert.Equal("{\"nodes\":[]}", version.CompiledJson);
    }

    /// <summary>未所属 Project への作成は 404。</summary>
    [Fact]
    public async Task CreateAsync_WhenNotProjectMember_ThrowsNotFound()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        _ = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var otherProjectId = Guid.NewGuid();
        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            ctx.Projects.Add(new ProjectRow
            {
                ProjectId = otherProjectId,
                TenantId = TestTenantIds.DefaultTenantId,
                Slug = "other",
                DisplayName = "other",
                CreatedAt = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync();
        }

        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()),
            new DefinitionServiceTestOverrides
            {
                ProjectAuth = new ProjectAuthorizationService(
                    new ProjectRepository(new DefaultIdGenerator()),
                    new FixedTenantContextAccessor(TestTenantIds.DefaultContext with { PrincipalId = TestPrincipalId }),
                    new DenyTenantAdminAuthorization())
            });

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() =>
            sut.CreateAsync(
                new CreateDefinitionRequest
                {
                    Name = "my-def",
                    Yaml = "workflow:\n  name: x\nstates: {}",
                    ProjectId = otherProjectId
                },
                CancellationToken.None));
    }

    /// <summary>reader の作成は 403。</summary>
    [Fact]
    public async Task CreateAsync_WhenReader_ThrowsForbidden()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()),
            new DefinitionServiceTestOverrides
            {
                ProjectAuth = new ProjectAuthorizationService(
                    new ProjectRepository(new DefaultIdGenerator()),
                    new FixedTenantContextAccessor(TestTenantIds.DefaultContext with { PrincipalId = TestPrincipalId }),
                    new DenyTenantAdminAuthorization())
            });

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() =>
            sut.CreateAsync(
                new CreateDefinitionRequest
                {
                    Name = "my-def",
                    Yaml = "workflow:\n  name: x\nstates: {}",
                    ProjectId = projectId
                },
                CancellationToken.None));
        Assert.Equal("PROJECT_ACCESS_DENIED", ex.Code);
    }

    /// <summary>
    /// 定義 INSERT 失敗時に display_ids と workflow_definitions の部分コミットが残らない。
    /// </summary>
    [Fact]
    public async Task CreateAsync_WhenDefinitionAddFails_LeavesNoDisplayIdOrDefinition()
    {
        // Arrange
        var defGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var display = new PersistingStubDisplayIdService { AllocateValue = "DEF-PARTIAL" };
        var compiler = new StubCompiler(compiledJson: "{}");
        var idGen = new FixedIdGenerator(defGuid);
        var sut = CreateDefinitionService(
            inDb.Factory,
            display,
            compiler,
            new StubDefinitionRepository
            {
                AddWithInitialVersionException = new InvalidOperationException("Simulated definition insert failure.")
            },
            idGen);
        var request = new CreateDefinitionRequest
        {
            Name = "my-def",
            Yaml = "workflow:\n  name: x\nstates: {}",
            ProjectId = projectId
        };

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CreateAsync(request, CancellationToken.None));

        await using var verifyDb = new CoreDbContext(inDb.Options);
        Assert.Equal(0, await verifyDb.DisplayIds.CountAsync());
        Assert.Equal(0, await verifyDb.Definitions.CountAsync());
        Assert.Equal(0, await verifyDb.DefinitionVersions.CountAsync());
    }

    /// <summary>
    /// 表示用識別子がない行は識別子文字列を返す。
    /// </summary>
    [Fact]
    public async Task ListPagedAsync_WhenDisplayIdMissing_FallsBackToDefinitionIdString()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();

        // Act
        // display_ids(kind=definition) を片方だけ入れて、もう片方は DisplayId が null になる状況を作る。
        var def1 = Guid.NewGuid();
        var def2 = Guid.NewGuid();
        var t1 = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, def1, "A", projectId, createdAt: t1);
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, def2, "B", projectId, createdAt: t2);
            ctx.DisplayIds.Add(new DisplayIdRow { Kind = "definition", DisplayId = "DISP-B", ResourceId = def2, CreatedAt = t2 });
            await ctx.SaveChangesAsync();
        }

        var display = new StubDisplayIdService();
        var compiler = new StubCompiler(compiledJson: "{}");
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);

        // Assert
        var page = await sut.ListPagedAsync(
            new DefinitionListPageQuery(
                Page: new PageQuery(0, 10),
                Sort: new SortQuery("createdAt", "asc"),
                NameContains: null),
            CancellationToken.None);
        Assert.Equal(2, page.TotalCount);
        Assert.Equal(2, page.Items.Count);

        // CreatedAt 昇順
        Assert.Equal(def1.ToString(), page.Items[0].DisplayId);
        Assert.Equal(projectId, page.Items[0].ProjectId);
        Assert.Equal("DISP-B", page.Items[1].DisplayId);
    }

    /// <summary>一覧の各要素に最後の実行（契約の状態）を付け、実行の無い定義は null にする。</summary>
    [Fact]
    public async Task ListPagedAsync_AttachesLastExecution_AndNullWhenNoExecution()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();
        var withExecution = Guid.NewGuid();
        var withoutExecution = Guid.NewGuid();
        var startedAt = new DateTime(2026, 11, 13, 9, 0, 0, DateTimeKind.Utc);
        var executionId = Guid.NewGuid();

        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            var (_, version) = DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, withExecution, "with", projectId);
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, withoutExecution, "without", projectId);
            ctx.Executions.Add(new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.DefaultTenantId,
                DefinitionId = withExecution,
                DefinitionVersionId = version.DefinitionVersionId,
                Status = ExecutionProjectionStatuses.Failed,
                StartedAt = startedAt,
                UpdatedAt = startedAt.AddMinutes(1),
                CancelRequested = false,
                RestartLost = false
            });
            ctx.DisplayIds.Add(new DisplayIdRow { Kind = "execution", DisplayId = "exe-last", ResourceId = executionId, CreatedAt = startedAt });
            await ctx.SaveChangesAsync();
        }

        var sut = CreateDefinitionService(inDb.Factory, new StubDisplayIdService(), new StubCompiler(compiledJson: "{}"), definitionsRepo, new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var page = await sut.ListPagedAsync(
            new DefinitionListPageQuery(Page: new PageQuery(0, 10), Sort: new SortQuery(null, null), NameContains: null),
            CancellationToken.None);

        // Assert
        var with = Assert.Single(page.Items, item => item.ResourceId == withExecution);
        Assert.NotNull(with.LastExecution);
        Assert.Equal("exe-last", with.LastExecution.DisplayId);
        Assert.Equal("FAILED", with.LastExecution.Status);
        Assert.Equal(startedAt, with.LastExecution.StartedAt);
        Assert.False(with.LastExecution.Waiting);
        Assert.Null(Assert.Single(page.Items, item => item.ResourceId == withoutExecution).LastExecution);
    }

    /// <summary>
    /// ページ取得で一致件数とHasMoreが総件数に応じて設定されることを確認する。
    /// </summary>
    [Fact]
    public async Task ListPagedAsync_HasMoreReflectsTotal()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();

        // Act
        var def1 = Guid.NewGuid();
        var def2 = Guid.NewGuid();
        var def3 = Guid.NewGuid();

        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, def1, "order-1", projectId, createdAt: DateTime.UtcNow.AddDays(-3));
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, def2, "order-2", projectId, createdAt: DateTime.UtcNow.AddDays(-2));
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, def3, "payment", projectId, createdAt: DateTime.UtcNow.AddDays(-1));
            await ctx.SaveChangesAsync();
        }

        var display = new StubDisplayIdService();
        var compiler = new StubCompiler(compiledJson: "{}");
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);

        // Assert
        var page = await sut.ListPagedAsync(
            new DefinitionListPageQuery(
                Page: new PageQuery(0, 1),
                Sort: new SortQuery(null, null),
                NameContains: "order"),
            CancellationToken.None);
        Assert.Equal(2, page.TotalCount);
        Assert.Single(page.Items);
        Assert.True(page.HasMore);
    }

    /// <summary>
    /// 識別子解決に失敗したとき未検出例外を投げる。
    /// </summary>
    [Fact]
    public async Task GetAsync_ThrowsNotFound_WhenResolveReturnsNull()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();

        var display = new StubDisplayIdService();
        var compiler = new StubCompiler("{}");
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetAsync(Guid.NewGuid().ToString(), CancellationToken.None));
    }

    /// <summary>
    /// 解決後に定義行がないとき未検出例外を投げる。
    /// </summary>
    [Fact]
    public async Task GetAsync_ThrowsNotFound_WhenRowMissing()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();

        var guid = Guid.NewGuid();
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|" + guid.ToString()] = guid;

        var compiler = new StubCompiler("{}");
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetAsync(guid.ToString(), CancellationToken.None));
    }

    /// <summary>
    /// project 権限がない呼び出し元は定義 GET で未検出になる。
    /// </summary>
    [Fact]
    public async Task GetAsync_ThrowsNotFound_WhenCallerLacksProjectRead()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var guid = Guid.NewGuid();
        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, guid, "def", projectId);
            await ctx.SaveChangesAsync();
        }

        var display = new StubDisplayIdService();
        display.ResolveMap["definition|" + guid] = guid;
        var tenant = new FixedTenantContextAccessor(new TenantContextState(
            TestTenantIds.OtherTenantId,
            "other",
            Guid.NewGuid(),
            TenantLifecycle.Active));
        var sut = CreateDefinitionService(
            inDb.Factory,
            display,
            new StubCompiler("{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()),
            new DefinitionServiceTestOverrides
            {
                ProjectAuth = new ProjectAuthorizationService(
                    new ProjectRepository(new DefaultIdGenerator()),
                    tenant,
                    new DenyTenantAdminAuthorization()),
                TenantAccessor = tenant,
            });

        // Act & Assert
        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetAsync(guid.ToString(), CancellationToken.None));
    }

    /// <summary>許可集合の外の定義 GET は RESOURCE_GRANT_DENIED。</summary>
    [Fact]
    public async Task GetAsync_WhenDefinitionOutsideGrant_ThrowsForbidden()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var guid = Guid.NewGuid();
        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, guid, "def", projectId);
            await ctx.SaveChangesAsync();
        }

        var display = new StubDisplayIdService();
        display.ResolveMap["definition|" + guid] = guid;
        var tenant = new FixedTenantContextAccessor(
            TestTenantIds.DefaultContext with { PrincipalId = TestPrincipalId });
        var sut = CreateDefinitionService(
            inDb.Factory,
            display,
            new StubCompiler("{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()),
            new DefinitionServiceTestOverrides
            {
                TenantAccessor = tenant,
                ResourceGrants = new PrincipalResourceGrantAuthorization(
                    new StaticGrantStore(
                    [
                        new PrincipalResourceGrantRow
                        {
                            ResourceKind = PrincipalResourceGrantKinds.Definition,
                            ResourceId = Guid.NewGuid()
                        }
                    ]),
                    tenant,
                    new UserPrincipalDataAccess())
            });

        // Act
        var act = () => sut.GetAsync(guid.ToString(), CancellationToken.None);

        // Assert
        var error = await Assert.ThrowsAsync<ForbiddenException>(act);
        Assert.Equal("RESOURCE_GRANT_DENIED", error.Code);
    }

    /// <summary>
    /// 表示用識別子が空のとき識別子文字列へフォールバックする。
    /// </summary>
    [Fact]
    public async Task GetAsync_WhenGetDisplayIdReturnsNull_FallsBackToUuidString()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();

        // Act
        var guid = Guid.NewGuid();
        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, guid, "def", projectId);
            await ctx.SaveChangesAsync();
        }

        var display = new StubDisplayIdService();
        display.ResolveMap["definition|" + guid.ToString()] = guid;
        // GetDisplayIdAsync は未登録 => null

        var compiler = new StubCompiler("{}");
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);

        // Assert
        var res = await sut.GetAsync(guid.ToString(), CancellationToken.None);
        Assert.Equal(guid.ToString(), res.DisplayId);
        Assert.Equal("def", res.Name);
    }

    /// <summary>
    /// コンパイル失敗時に、422 用の検証例外へラップして返す。
    /// </summary>
    [Fact]
    public async Task CreateAsync_WhenCompilerThrowsArgumentException_WrapsToApiValidationException()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();
        var display = new StubDisplayIdService();
        var compiler = new ThrowingCompiler(new ArgumentException("yaml parse failed"));
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);
        var request = new CreateDefinitionRequest { Name = "def", Yaml = "invalid: [", ProjectId = Guid.NewGuid() };

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() => sut.CreateAsync(request, CancellationToken.None));

        // Assert
        Assert.Equal(DefinitionValidationMessages.ValidationFailed, ex.Message);
        Assert.NotNull(ex.Details);
        Assert.IsType<ArgumentException>(ex.InnerException);
    }

    /// <summary>Engine 検証失敗時は details にルール単位 code を載せる。</summary>
    [Fact]
    public async Task CreateAsync_WhenCompilerThrowsDefinitionValidationException_IncludesRuleCode()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();
        var display = new StubDisplayIdService();
        var compiler = new ThrowingCompiler(new DefinitionValidationException(
            new ValidationResult(
            [
                new ValidationIssue("ForkRegion.EgressWithoutJoin", "egress", "Left")
            ])));
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);
        var request = new CreateDefinitionRequest { Name = "def", Yaml = "workflow:\n  name: A2", ProjectId = Guid.NewGuid() };

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() => sut.CreateAsync(request, CancellationToken.None));

        // Assert
        Assert.Equal(DefinitionValidationMessages.ValidationFailed, ex.Message);
        var detailsJson = System.Text.Json.JsonSerializer.Serialize(ex.Details);
        Assert.Contains("ForkRegion.EgressWithoutJoin", detailsJson, StringComparison.Ordinal);
        Assert.Contains("Left", detailsJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// 既存定義を更新し、yaml と compiled_json が反映される。
    /// </summary>
    [Fact]
    public async Task UpdateAsync_UpdatesExistingDefinition()
    {
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();
        var guid = Guid.NewGuid();
        var createdAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId,
                guid,
                "old",
                projectId,
                sourceYaml: "workflow:\n  name: old",
                compiledJson: "{\"old\":true}",
                createdAt: createdAt);
            await ctx.SaveChangesAsync();
        }

        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = guid;
        display.DisplayMap[("definition", "DEF-1")] = "DEF-1";
        var compiler = new StubCompiler(compiledJson: "{\"new\":true}");
        var idGen = new FixedIdGenerator(Guid.NewGuid());
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, idGen);

        var res = await sut.UpdateAsync("DEF-1", new UpdateDefinitionRequest
        {
            Name = "new",
            Yaml = "workflow:\n  name: new"
        }, CancellationToken.None);

        Assert.Equal("new", res.Name);
        Assert.Equal("DEF-1", res.DisplayId);
        Assert.Equal(createdAt, res.CreatedAt);
        Assert.True(res.UpdatedAt > createdAt);
        Assert.Equal("workflow:\n  name: new", res.Yaml);

        Assert.Equal(2, res.LatestVersion);

        await using var verify = new CoreDbContext(inDb.Options);
        var definition = await verify.Definitions.FirstAsync(x => x.DefinitionId == guid);
        Assert.Equal("new", definition.Name);
        Assert.Equal(2, definition.LatestVersion);
        Assert.True(definition.UpdatedAt > createdAt);

        var versions = await verify.DefinitionVersions.Where(x => x.DefinitionId == guid).OrderBy(x => x.Version).ToListAsync();
        Assert.Equal(2, versions.Count);
        Assert.Equal("workflow:\n  name: old", versions[0].SourceYaml);
        Assert.Equal("{\"old\":true}", versions[0].CompiledJson);
        Assert.Equal("workflow:\n  name: new", versions[1].SourceYaml);
        Assert.Equal("{\"new\":true}", versions[1].CompiledJson);
    }

    /// <summary>更新時のコンパイル失敗を 422 用検証例外へラップする。</summary>
    [Fact]
    public async Task UpdateAsync_WhenCompilerThrows_WrapsToApiValidationException()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();
        var guid = Guid.NewGuid();
        var createdAt = DateTime.UtcNow;
        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId,
                guid,
                "old",
                projectId,
                sourceYaml: "workflow:\n  name: old",
                createdAt: createdAt);
            await ctx.SaveChangesAsync();
        }

        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = guid;
        var compiler = new ThrowingCompiler(new ArgumentException("yaml invalid"));
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() =>
            sut.UpdateAsync("DEF-1", new UpdateDefinitionRequest { Name = "n", Yaml = "bad" }, CancellationToken.None));

        // Assert
        Assert.Equal(DefinitionValidationMessages.ValidationFailed, ex.Message);
        Assert.IsType<ArgumentException>(ex.InnerException);
    }

    /// <summary>更新時の Engine 検証失敗は details にルール単位 code を載せる。</summary>
    [Fact]
    public async Task UpdateAsync_WhenCompilerThrowsDefinitionValidationException_IncludesRuleCode()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();
        var guid = Guid.NewGuid();
        await using (var ctx = new CoreDbContext(inDb.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId,
                guid,
                "old",
                projectId,
                sourceYaml: "workflow:\n  name: old",
                createdAt: DateTime.UtcNow);
            await ctx.SaveChangesAsync();
        }

        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = guid;
        var compiler = new ThrowingCompiler(new DefinitionValidationException(
            new ValidationResult(
            [
                new ValidationIssue("ForkRegion.JoinNotFed", "not fed", "Join")
            ])));
        var sut = CreateDefinitionService(inDb.Factory, display, compiler, definitionsRepo, new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() =>
            sut.UpdateAsync("DEF-1", new UpdateDefinitionRequest { Name = "n", Yaml = "bad" }, CancellationToken.None));

        // Assert
        Assert.Equal(DefinitionValidationMessages.ValidationFailed, ex.Message);
        var detailsJson = System.Text.Json.JsonSerializer.Serialize(ex.Details);
        Assert.Contains("ForkRegion.JoinNotFed", detailsJson, StringComparison.Ordinal);
        Assert.Contains("Join", detailsJson, StringComparison.Ordinal);
        Assert.IsType<DefinitionValidationException>(ex.InnerException);
    }

    /// <summary>action input schema 検証失敗時に state / actionId / jsonPath を details に含める。</summary>
    [Fact]
    public async Task CreateAsync_WhenSchemaValidationFails_IncludesStructuredDetails()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionsRepo = TestRepositoryFactory.CreateDefinitionRepository();
        var display = new StubDisplayIdService();
        var errors = new[]
        {
            new ActionInputValidationError(
                "Call",
                WellKnownActionIds.Sleep,
                "$.input.duration",
                "Required input property 'duration' is missing."),
        };
        var compiler = new ThrowingCompiler(new ActionInputSchemaValidationException(errors));
        var sut = CreateDefinitionService(
            inDb.Factory,
            display,
            compiler,
            definitionsRepo,
            new FixedIdGenerator(Guid.NewGuid()));
        var request = new CreateDefinitionRequest
        {
            Name = "W",
            Yaml = """
                workflow:
                  name: W
                states:
                  Call:
                    action: statevia.action.builtin.execution.sleep
                    input:
                      method: GET
                    on:
                      Completed:
                        end: true
                """,
            ProjectId = Guid.NewGuid(),
        };

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() =>
            sut.CreateAsync(request, CancellationToken.None));

        // Assert
        Assert.Equal(DefinitionValidationMessages.ValidationFailed, ex.Message);
        Assert.NotNull(ex.Details);
        var detailsJson = System.Text.Json.JsonSerializer.Serialize(ex.Details);
        Assert.Contains("Call", detailsJson, StringComparison.Ordinal);
        Assert.Contains(WellKnownActionIds.Sleep, detailsJson, StringComparison.Ordinal);
        Assert.Contains("$.input.duration", detailsJson, StringComparison.Ordinal);
        Assert.DoesNotContain("GET", detailsJson, StringComparison.Ordinal);
    }

    /// <summary>削除 API は冪等 204 を返す。</summary>
    [Fact]
    public async Task DeleteAsync_Completes_WhenRepositoryReportsDeleted()
    {
        // Arrange
        var defId = Guid.NewGuid();
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DISP-1"] = defId;
        var definitionsRepo = new StubDefinitionRepository
        {
            LatestDetail = StubDefinitionRepositoryFactory.ForDefinition(defId, TestTenantIds.DefaultTenantId, "def").LatestDetail,
            SoftDeleteOutcome = DefinitionSoftDeleteOutcome.Deleted
        };
        using var inDb = new InMemoryTestDatabase();
        var sut = CreateDefinitionService(inDb.Factory, display, new StubCompiler("{}"), definitionsRepo, new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var exception = await Record.ExceptionAsync(() => sut.DeleteAsync("DISP-1", CancellationToken.None));

        // Assert
        Assert.Null(exception);
        Assert.Equal(defId, definitionsRepo.LastSoftDeletedDefinitionId);
    }

    /// <summary>未削除定義への restore は StateConflictException。</summary>
    [Fact]
    public async Task RestoreAsync_ThrowsStateConflict_WhenDefinitionIsActive()
    {
        // Arrange
        var defId = Guid.NewGuid();
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DISP-1"] = defId;
        var definitionsRepo = StubDefinitionRepositoryFactory.ForDefinition(defId, TestTenantIds.DefaultTenantId, "def");
        using var inDb = new InMemoryTestDatabase();
        var sut = CreateDefinitionService(inDb.Factory, display, new StubCompiler("{}"), definitionsRepo, new FixedIdGenerator(Guid.NewGuid()));

        // Act & Assert
        await Assert.ThrowsAsync<StateConflictException>(() => sut.RestoreAsync("DISP-1", CancellationToken.None));
    }

    /// <summary>削除済み定義の restore は詳細を返し、SaveChanges 前の AsNoTracking 再取得に依存しない。</summary>
    [Fact]
    public async Task RestoreAsync_ReturnsDefinition_WhenDeleted()
    {
        // Arrange
        var defId = Guid.NewGuid();
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DISP-1"] = defId;
        display.DisplayMap[("definition", "DISP-1")] = "DISP-1";
        var deletedAt = DateTime.UtcNow.AddHours(-1);
        var baseRepo = StubDefinitionRepositoryFactory.ForDefinition(
            defId,
            TestTenantIds.DefaultTenantId,
            "def",
            deletedAt: deletedAt);
        var restoredDefinition = new DefinitionRow
        {
            DefinitionId = defId,
            TenantId = TestTenantIds.DefaultTenantId,
            ProjectId = baseRepo.DeletedCatalogEntry!.ProjectId,
            Slug = baseRepo.DeletedCatalogEntry.Slug,
            Name = "def",
            LatestVersion = 1,
            CreatedAt = baseRepo.DeletedCatalogEntry.CreatedAt,
            UpdatedAt = DateTime.UtcNow,
            DeletedAt = null
        };
        var definitionsRepo = new StubDefinitionRepository
        {
            LatestDetail = baseRepo.LatestDetail,
            DeletedCatalogEntry = baseRepo.DeletedCatalogEntry,
            RestoreDetail = new DefinitionDetail
            {
                Definition = restoredDefinition,
                Version = baseRepo.LatestDetail!.Version
            }
        };
        using var inDb = new InMemoryTestDatabase();
        var sut = CreateDefinitionService(inDb.Factory, display, new StubCompiler("{}"), definitionsRepo, new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var response = await sut.RestoreAsync("DISP-1", CancellationToken.None);

        // Assert
        Assert.Equal("DISP-1", response.DisplayId);
        Assert.Equal("def", response.Name);
        Assert.Null(response.DeletedAt);
    }

    /// <summary>検証成功時は catalog へ保存せず、コンパイラだけを呼ぶ。</summary>
    [Fact]
    public async Task ValidateAsync_WhenCompilerSucceeds_DoesNotCallRepository()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var definitionsRepo = new StubDefinitionRepository();
        var compiler = new StubCompiler("{}");
        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            compiler,
            definitionsRepo,
            new FixedIdGenerator(Guid.NewGuid()));
        var request = new ValidateDefinitionRequest { Name = "from-request", Yaml = "workflow:\n  name: from-yaml" };

        // Act
        var response = await sut.ValidateAsync(request, CancellationToken.None);

        // Assert
        Assert.True(response.Valid);
        Assert.Equal("from-request", response.Name);
        Assert.Equal(1, compiler.CallCount);
        Assert.Equal(0, definitionsRepo.AddWithInitialVersionCallCount);
    }

    /// <summary>リクエスト名が空ならコンパイル結果の名前を実効名にする。</summary>
    [Fact]
    public async Task ValidateAsync_WhenRequestNameOmitted_UsesCompiledName()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var compiler = new StubCompiler("{}", compiledNameOverride: "from-yaml");
        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            compiler,
            new StubDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var response = await sut.ValidateAsync(
            new ValidateDefinitionRequest { Yaml = "workflow:\n  name: from-yaml" },
            CancellationToken.None);

        // Assert
        Assert.True(response.Valid);
        Assert.Equal("from-yaml", response.Name);
    }

    /// <summary>リクエスト名とコンパイル名が両方空なら 422。</summary>
    [Fact]
    public async Task ValidateAsync_WhenEffectiveNameEmpty_ThrowsApiValidationException()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var compiler = new StubCompiler("{}", compiledNameOverride: "  ");
        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            compiler,
            new StubDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() =>
            sut.ValidateAsync(new ValidateDefinitionRequest { Yaml = "workflow: {}" }, CancellationToken.None));

        // Assert
        Assert.Equal(DefinitionValidationMessages.ValidationFailed, ex.Message);
        var detailsJson = System.Text.Json.JsonSerializer.Serialize(ex.Details);
        Assert.Contains("\"field\":\"name\"", detailsJson, StringComparison.Ordinal);
    }

    /// <summary>検証のコンパイル失敗は create と同じ 422 写像にする。</summary>
    [Fact]
    public async Task ValidateAsync_WhenCompilerThrowsDefinitionValidationException_IncludesRuleCode()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var compiler = new ThrowingCompiler(new DefinitionValidationException(
            new ValidationResult(
            [
                new ValidationIssue("ForkRegion.EgressWithoutJoin", "egress", "Left")
            ])));
        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            compiler,
            new StubDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()));

        // Act
        var ex = await Assert.ThrowsAsync<ApiValidationException>(() =>
            sut.ValidateAsync(
                new ValidateDefinitionRequest { Name = "def", Yaml = "workflow:\n  name: A2" },
                CancellationToken.None));

        // Assert
        Assert.Equal(DefinitionValidationMessages.ValidationFailed, ex.Message);
        var detailsJson = System.Text.Json.JsonSerializer.Serialize(ex.Details);
        Assert.Contains("ForkRegion.EgressWithoutJoin", detailsJson, StringComparison.Ordinal);
    }

    /// <summary>definitions.write が無いと検証は Forbidden になる。</summary>
    [Fact]
    public async Task ValidateAsync_WhenWritePermissionDenied_ThrowsForbiddenException()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var compiler = new StubCompiler("{}");
        var sut = CreateDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            compiler,
            new StubDefinitionRepository(),
            new FixedIdGenerator(Guid.NewGuid()),
            new DefinitionServiceTestOverrides
            {
                RuntimeAuth = new DenyingRuntimePermissionAuthorization(),
            });

        // Act
        var ex = await Assert.ThrowsAsync<ForbiddenException>(() =>
            sut.ValidateAsync(
                new ValidateDefinitionRequest { Name = "def", Yaml = "workflow:\n  name: def" },
                CancellationToken.None));

        // Assert
        Assert.Equal("PERMISSION_DENIED", ex.Code);
        Assert.Equal(0, compiler.CallCount);
    }

    /// <summary>指定した許可行だけを返す。</summary>
    private sealed class StaticGrantStore(IReadOnlyList<PrincipalResourceGrantRow> rows) : IPrincipalResourceGrantStore
    {
        /// <inheritdoc />
        public Task<IReadOnlyList<PrincipalResourceGrantRow>> ListAsync(
            Guid principalId,
            CancellationToken cancellationToken)
        {
            _ = principalId;
            _ = cancellationToken;
            return Task.FromResult(rows);
        }

        /// <inheritdoc />
        public Task ReplaceAsync(
            Guid principalId,
            IReadOnlyCollection<Guid> projectIds,
            IReadOnlyCollection<Guid> definitionIds,
            AuditRecord auditRecord,
            CancellationToken cancellationToken)
        {
            _ = principalId;
            _ = projectIds;
            _ = definitionIds;
            _ = cancellationToken;
            return Task.CompletedTask;
        }
    }

    /// <summary>どの Principal も有効な User として返す。</summary>
    private sealed class UserPrincipalDataAccess : IPrincipalDataAccess
    {
        /// <inheritdoc />
        public Task<PrincipalInfo?> FindPrincipalAsync(Guid principalId, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return Task.FromResult<PrincipalInfo?>(new PrincipalInfo(
                principalId,
                TestTenantIds.DefaultTenantId,
                PrincipalType.User,
                true,
                null,
                null));
        }

        /// <inheritdoc />
        public Task<TenantInfo?> FindTenantAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return Task.FromResult<TenantInfo?>(new TenantInfo(tenantId, "default", TenantLifecycle.Active));
        }

        /// <inheritdoc />
        public Task<bool> IsTenantAdminAsync(Guid principalId, CancellationToken cancellationToken)
        {
            _ = principalId;
            _ = cancellationToken;
            return Task.FromResult(false);
        }

        /// <inheritdoc />
        public Task<IReadOnlyList<string>> ExpandPrincipalPermissionKeysAsync(
            Guid principalId,
            CancellationToken cancellationToken)
        {
            _ = principalId;
            _ = cancellationToken;
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        /// <inheritdoc />
        public Task<IReadOnlyList<GroupSnapshot>> GetGroupSnapshotsForPrincipalAsync(
            Guid principalId,
            CancellationToken cancellationToken)
        {
            _ = principalId;
            _ = cancellationToken;
            return Task.FromResult<IReadOnlyList<GroupSnapshot>>([]);
        }
    }

    private sealed class DenyingRuntimePermissionAuthorization : IRuntimePermissionAuthorization
    {
        public Task EnsurePermissionAsync(string permissionKey, CancellationToken cancellationToken)
        {
            _ = permissionKey;
            _ = cancellationToken;
            throw new ForbiddenException("Insufficient permission.", "PERMISSION_DENIED");
        }
    }
}

