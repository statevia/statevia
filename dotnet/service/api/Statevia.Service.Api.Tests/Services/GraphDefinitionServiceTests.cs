using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Services;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

public sealed class GraphDefinitionServiceTests
{
    private static GraphDefinitionService CreateSut(
        InMemoryTestDatabase db,
        StubDisplayIdService display,
        ITenantContextAccessor? tenant = null,
        PrincipalResourceGrantAuthorization? resourceGrants = null)
    {
        var tenantContext = tenant ?? new FixedTenantContextAccessor(TestTenantIds.DefaultContext);
        var grants = resourceGrants ?? new PrincipalResourceGrantAuthorization(
            new EmptyPrincipalResourceGrantStore(),
            tenantContext,
            new MissingPrincipalDataAccess());
        return new GraphDefinitionService(
            new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(db.Factory)),
            display,
            TestRepositoryFactory.CreateDefinitionRepository(),
            tenantContext,
            new AllowAllRuntimePermissionAuthorization(),
            new AllowAllProjectAuthorizationService(),
            grants);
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
        await ctx.SaveChangesAsync().ConfigureAwait(false);
        return project.ProjectId;
    }

    private sealed class StubDisplayIdService : IDisplayIdService
    {
        private readonly Guid? _resolveResult;
        public StubDisplayIdService(Guid? resolveResult) => _resolveResult = resolveResult;



        public Task<Guid?> ResolveAsync(string kind, string idOrUuid, CancellationToken ct = default) =>
            Task.FromResult(_resolveResult);

        public Task<string?> GetDisplayIdAsync(string kind, string idOrUuid, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, string>> GetDisplayIdsAsync(string kind, IEnumerable<Guid> resourceIds, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// 識別子解決に失敗したとき未検出例外を投げる。
    /// </summary>
    [Fact]
    public async Task GetByGraphIdAsync_ThrowsNotFound_WhenResolveReturnsNull()
    {
        // Act & Assert
        using var db = new InMemoryTestDatabase();
        var sut = CreateSut(db, new StubDisplayIdService(resolveResult: null));

        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetByGraphIdAsync("G", CancellationToken.None));
    }

    /// <summary>
    /// 定義行が見つからないとき未検出例外を投げる。
    /// </summary>
    [Fact]
    public async Task GetByGraphIdAsync_ThrowsNotFound_WhenDefinitionRowMissing()
    {
        // Act & Assert
        using var db = new InMemoryTestDatabase();
        var uuid = Guid.NewGuid();
        var sut = CreateSut(db, new StubDisplayIdService(uuid));

        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetByGraphIdAsync("G", CancellationToken.None));
    }

    /// <summary>
    /// 変換済み定義からノード種別とエッジを期待どおりに構築する。
    /// </summary>
    [Fact]
    public async Task GetByGraphIdAsync_BuildsNodesAndEdgesWithExpectedNodeTypes()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uuid = Guid.NewGuid();
        var graphId = "graph-1";

        // Act
        var compiledJson = """
            {
              "name": "g1",
              "initialState": "StartState",
              "transitions": {
                "StartState": {
                  "Completed": {
                    "next": "WaitState",
                    "fork": null,
                    "end": false
                  }
                },
                "WaitState": {
                  "Completed": {
                    "next": "ForkState",
                    "fork": null,
                    "end": false
                  }
                },
                "EndState": {
                  "Completed": {
                    "next": null,
                    "fork": null,
                    "end": true
                  }
                }
              },
              "forkTable": {
                "ForkState": ["JoinState"]
              },
              "joinTable": {
                "JoinState": ["WaitState", "ForkState"]
              },
              "waitEventRouteTable": {
                "WaitState": {
                  "UserApproved": { "next": "JoinState" }
                }
              }
            }
            """;

        var projectId = await SeedDefaultTenantAndProjectAsync(db.Options);

        await using (var ctx = new CoreDbContext(db.Options))
        {
            var now = DateTime.UtcNow;
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, uuid, "def", projectId, compiledJson: compiledJson, createdAt: now);
            await ctx.SaveChangesAsync();
        }

        var sut = CreateSut(db, new StubDisplayIdService(uuid));
        var res = await sut.GetByGraphIdAsync(graphId, CancellationToken.None);

        // Assert
        Assert.Equal(graphId, res.GraphId);

        var nodeById = new Dictionary<string, GraphNodeDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in res.Nodes)
            nodeById[n.NodeName] = n;

        Assert.Equal("Start", nodeById["StartState"].NodeType);
        Assert.Equal("Wait", nodeById["WaitState"].NodeType);
        Assert.Equal("Fork", nodeById["ForkState"].NodeType);
        Assert.Equal("Join", nodeById["JoinState"].NodeType);
        Assert.Equal("End", nodeById["EndState"].NodeType);

        Assert.Contains(res.Edges, e => e.From == "StartState" && e.To == "WaitState");
        Assert.Contains(res.Edges, e => e.From == "WaitState" && e.To == "ForkState");
        Assert.Contains(res.Edges, e => e.From == "WaitState" && e.To == "JoinState");
        Assert.Contains(res.Edges, e => e.From == "ForkState" && e.To == "JoinState");
    }

    /// <summary>
    /// ネスト Fork では OuterJoin の Join.all に InnerFork が含まれても、
    /// 定義グラフに InnerFork→OuterJoin の幽霊辺を描かない。
    /// </summary>
    [Fact]
    public async Task GetByGraphIdAsync_NestedFork_DoesNotDrawJoinEdgeFromInnerForkToOuterJoin()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uuid = Guid.NewGuid();
        var graphId = uuid.ToString("N")[..10];
        const string compiledJson = """
            {
              "name": "NestedForkSample",
              "initialState": "nest.start",
              "transitions": {
                "nest.start": { "Completed": { "next": "nest.outer.fork", "fork": null, "end": false } },
                "nest.outer.fork": { "Completed": { "next": null, "fork": ["nest.outer.fast", "nest.inner.fork"], "end": false } },
                "nest.outer.fast": { "Completed": { "next": "nest.outer.join", "fork": null, "end": false } },
                "nest.inner.fork": { "Completed": { "next": null, "fork": ["nest.inner.a", "nest.inner.b"], "end": false } },
                "nest.inner.a": { "Completed": { "next": "nest.inner.join", "fork": null, "end": false } },
                "nest.inner.b": { "Completed": { "next": "nest.inner.join", "fork": null, "end": false } },
                "nest.inner.join": { "Joined": { "next": "nest.outer.join", "fork": null, "end": false } },
                "nest.outer.join": { "Joined": { "next": "nest.end", "fork": null, "end": false } },
                "nest.end": { "Completed": { "next": null, "fork": null, "end": true } }
              },
              "forkTable": {
                "nest.outer.fork": ["nest.outer.fast", "nest.inner.fork"],
                "nest.inner.fork": ["nest.inner.a", "nest.inner.b"]
              },
              "joinTable": {
                "nest.inner.join": ["nest.inner.a", "nest.inner.b"],
                "nest.outer.join": ["nest.outer.fast", "nest.inner.fork"]
              }
            }
            """;

        var projectId = await SeedDefaultTenantAndProjectAsync(db.Options);

        await using (var ctx = new CoreDbContext(db.Options))
        {
            var now = DateTime.UtcNow;
            DefinitionTestData.AddDefinitionWithVersion(
                ctx, TestTenantIds.DefaultTenantId, uuid, "nested", projectId, compiledJson: compiledJson, createdAt: now);
            await ctx.SaveChangesAsync();
        }

        var sut = CreateSut(db, new StubDisplayIdService(uuid));

        // Act
        var res = await sut.GetByGraphIdAsync(graphId, CancellationToken.None);

        // Assert
        Assert.Contains(res.Edges, e => e.From == "nest.outer.fast" && e.To == "nest.outer.join");
        Assert.Contains(res.Edges, e => e.From == "nest.inner.join" && e.To == "nest.outer.join");
        Assert.DoesNotContain(res.Edges, e => e.From == "nest.inner.fork" && e.To == "nest.outer.join");
    }

    /// <summary>
    /// 枝先頭 action の先に内側 Fork があるとき、mid→outer.join の幽霊辺を描かない。
    /// </summary>
    [Fact]
    public async Task GetByGraphIdAsync_InnerForkAfterMidAction_DoesNotDrawJoinEdgeFromMidToOuterJoin()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uuid = Guid.NewGuid();
        var graphId = uuid.ToString("N")[..10];
        const string compiledJson = """
            {
              "name": "D3InnerForkFromMidBranch",
              "initialState": "start",
              "transitions": {
                "start": { "Completed": { "next": "outer.fork", "fork": null, "end": false } },
                "outer.fork": { "Completed": { "next": null, "fork": ["outer.fast", "mid"], "end": false } },
                "outer.fast": { "Completed": { "next": "outer.join", "fork": null, "end": false } },
                "mid": { "Completed": { "next": "inner.fork", "fork": null, "end": false } },
                "inner.fork": { "Completed": { "next": null, "fork": ["inner.a", "inner.b"], "end": false } },
                "inner.a": { "Completed": { "next": "inner.join", "fork": null, "end": false } },
                "inner.b": { "Completed": { "next": "inner.join", "fork": null, "end": false } },
                "inner.join": { "Joined": { "next": "outer.join", "fork": null, "end": false } },
                "outer.join": { "Joined": { "next": "end", "fork": null, "end": false } },
                "end": { "Completed": { "next": null, "fork": null, "end": true } }
              },
              "forkTable": {
                "outer.fork": ["outer.fast", "mid"],
                "inner.fork": ["inner.a", "inner.b"]
              },
              "joinTable": {
                "inner.join": ["inner.a", "inner.b"],
                "outer.join": ["outer.fast", "mid"]
              }
            }
            """;

        var projectId = await SeedDefaultTenantAndProjectAsync(db.Options);

        await using (var ctx = new CoreDbContext(db.Options))
        {
            var now = DateTime.UtcNow;
            DefinitionTestData.AddDefinitionWithVersion(
                ctx, TestTenantIds.DefaultTenantId, uuid, "d3-mid", projectId, compiledJson: compiledJson, createdAt: now);
            await ctx.SaveChangesAsync();
        }

        var sut = CreateSut(db, new StubDisplayIdService(uuid));

        // Act
        var res = await sut.GetByGraphIdAsync(graphId, CancellationToken.None);

        // Assert
        Assert.Contains(res.Edges, e => e.From == "outer.fast" && e.To == "outer.join");
        Assert.Contains(res.Edges, e => e.From == "inner.join" && e.To == "outer.join");
        Assert.Contains(res.Edges, e => e.From == "mid" && e.To == "inner.fork");
        Assert.DoesNotContain(res.Edges, e => e.From == "mid" && e.To == "outer.join");
        Assert.DoesNotContain(res.Edges, e => e.From == "inner.fork" && e.To == "outer.join");
        Assert.DoesNotContain(res.Edges, e => e.From == "inner.a" && e.To == "outer.join");
    }

    /// <summary>
    /// 終端遷移がない状態を通常ノードとして組み立てる。
    /// </summary>
    [Fact]
    public async Task GetByGraphIdAsync_BuildsTaskNodeType_WhenTransitionsExistButNoEndTargets()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uuid = Guid.NewGuid();
        var graphId = "graph-task";

        // Act
        var compiledJson = """
            {
              "name": "g1",
              "initialState": "StartState",
              "transitions": {
                "StartState": {
                  "Completed": {
                    "next": "TaskState",
                    "fork": null,
                    "end": false
                  }
                },
                "TaskState": {
                  "Completed": {
                    "next": null,
                    "fork": null,
                    "end": false
                  }
                }
              }
            }
            """;

        var projectId = await SeedDefaultTenantAndProjectAsync(db.Options);

        await using (var ctx = new CoreDbContext(db.Options))
        {
            var now = DateTime.UtcNow;
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, uuid, "def", projectId, compiledJson: compiledJson, createdAt: now);
            await ctx.SaveChangesAsync();
        }

        var sut = CreateSut(db, new StubDisplayIdService(uuid));
        var res = await sut.GetByGraphIdAsync(graphId, CancellationToken.None);

        var nodeById = new Dictionary<string, GraphNodeDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in res.Nodes)
            nodeById[n.NodeName] = n;

        // Assert
        Assert.Equal("Start", nodeById["StartState"].NodeType);
        Assert.Equal("Task", nodeById["TaskState"].NodeType);
    }

    /// <summary>
    /// conditionalTransitions（cases/default）の遷移先もエッジへ展開される。
    /// </summary>
    [Fact]
    public async Task GetByGraphIdAsync_IncludesEdgesFromConditionalTransitions()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uuid = Guid.NewGuid();
        var graphId = "graph-conditional";

        var compiledJson = """
            {
              "name": "g1",
              "initialState": "start",
              "transitions": {
                "start": {
                  "Completed": {
                    "next": "slowStep",
                    "fork": null,
                    "end": false
                  }
                }
              },
              "conditionalTransitions": {
                "slowStep": {
                  "Completed": {
                    "linearTarget": null,
                    "cases": [
                      {
                        "target": {
                          "next": "endNode",
                          "fork": null,
                          "end": false
                        }
                      }
                    ],
                    "defaultTarget": {
                      "next": "fork1",
                      "fork": null,
                      "end": false
                    }
                  }
                }
              }
            }
            """;

        var projectId = await SeedDefaultTenantAndProjectAsync(db.Options);

        await using (var ctx = new CoreDbContext(db.Options))
        {
            var now = DateTime.UtcNow;
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, uuid, "def", projectId, compiledJson: compiledJson, createdAt: now);
            await ctx.SaveChangesAsync();
        }

        var sut = CreateSut(db, new StubDisplayIdService(uuid));

        // Act
        var res = await sut.GetByGraphIdAsync(graphId, CancellationToken.None);

        // Assert
        Assert.Contains(res.Edges, e => e.From == "start" && e.To == "slowStep");
        Assert.Contains(res.Edges, e => e.From == "slowStep" && e.To == "fork1");
        Assert.Contains(res.Edges, e => e.From == "slowStep" && e.To == "endNode");
    }

    /// <summary>
    /// 変換済み定義が空値のとき空の構成要素を返す。
    /// </summary>
    [Fact]
    public async Task GetByGraphIdAsync_WhenCompiledJsonIsNull_ReturnsEmpty()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uuid = Guid.NewGuid();
        var graphId = "graph-empty";

        // Act
        var projectId = await SeedDefaultTenantAndProjectAsync(db.Options);

        await using (var ctx = new CoreDbContext(db.Options))
        {
            var now = DateTime.UtcNow;
            DefinitionTestData.AddDefinitionWithVersion(ctx, TestTenantIds.DefaultTenantId, uuid, "def", projectId, compiledJson: "null", createdAt: now);
            await ctx.SaveChangesAsync();
        }

        var sut = CreateSut(db, new StubDisplayIdService(uuid));
        var res = await sut.GetByGraphIdAsync(graphId, CancellationToken.None);

        // Assert
        Assert.Empty(res.Nodes);
        Assert.Empty(res.Edges);
    }

    /// <summary>実行リソース許可の外の定義グラフは 403 になる。</summary>
    [Fact]
    public async Task GetByGraphIdAsync_WhenDefinitionOutsideGrant_ThrowsForbidden()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uuid = Guid.NewGuid();
        var projectId = await SeedDefaultTenantAndProjectAsync(db.Options);
        await using (var ctx = new CoreDbContext(db.Options))
        {
            DefinitionTestData.AddDefinitionWithVersion(
                ctx,
                TestTenantIds.DefaultTenantId,
                uuid,
                "def",
                projectId,
                compiledJson: "null",
                createdAt: DateTime.UtcNow);
            await ctx.SaveChangesAsync();
        }

        var principalId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var tenant = new FixedTenantContextAccessor(
            TestTenantIds.DefaultContext with { PrincipalId = principalId });
        var grants = new PrincipalResourceGrantAuthorization(
            new DefinitionGrantStore(Guid.NewGuid()),
            tenant,
            new UserPrincipalDataAccess());
        var sut = CreateSut(db, new StubDisplayIdService(uuid), tenant, grants);

        // Act
        var act = () => sut.GetByGraphIdAsync("graph-denied", CancellationToken.None);

        // Assert
        var error = await Assert.ThrowsAsync<ForbiddenException>(act);
        Assert.Equal("RESOURCE_GRANT_DENIED", error.Code);
    }

    /// <summary>指定した定義 ID の許可行だけを返す。</summary>
    private sealed class DefinitionGrantStore(Guid definitionId) : IPrincipalResourceGrantStore
    {
        /// <inheritdoc />
        public Task<IReadOnlyList<PrincipalResourceGrantRow>> ListAsync(
            Guid principalId,
            CancellationToken cancellationToken)
        {
            _ = principalId;
            _ = cancellationToken;
            IReadOnlyList<PrincipalResourceGrantRow> rows =
            [
                new()
                {
                    ResourceKind = PrincipalResourceGrantKinds.Definition,
                    ResourceId = definitionId
                }
            ];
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
}

