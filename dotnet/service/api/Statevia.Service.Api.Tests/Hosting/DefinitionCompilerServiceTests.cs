using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Visibility;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Definition.Validation;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.Execution;
using Statevia.Core.Engine.Infrastructure;
using Statevia.Core.Engine.Scheduler;
using Statevia.Service.Api.Application.Actions;
using Statevia.Service.Api.Application.Actions.Builtins;
using Statevia.Service.Api.Application.Actions.Validation;
using Statevia.Service.Api.Application.Actions.Versioning;
using Statevia.Service.Api.Application.Definition;
using Statevia.Service.Api.Hosting;
using System.Text.Json;
using System.Text.Json.Nodes;
using ActionExecutionTestSupport = Statevia.Service.Api.Tests.Application.Actions.Execution.ActionExecutionTestSupport;
using Statevia.Infrastructure.Modules.Manifests;

namespace Statevia.Service.Api.Tests.Hosting;

public sealed class DefinitionCompilerServiceTests
{
    private static ExecutionEngine CreateTestEngine(int maxParallelism = 4) =>
        new(
            new DefaultScheduler(maxParallelism),
            new DefaultExecutionInstanceFactory(),
            new UuidV7ExecutionIdGenerator(),
            NullLoggerFactory.Instance);

    private static DefinitionLoadStrategy CreateDefaultStrategy() =>
        new DefinitionLoadStrategy(new StateWorkflowDefinitionLoader(), new NodesWorkflowDefinitionLoader());

    private static readonly Guid TestTenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static DefinitionCompilerService CreateSut(IActionCatalog? catalog = null)
    {
        catalog ??= ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        var provider = ActionExecutionTestSupport.CreateProvider(catalog);
        return new DefinitionCompilerService(
            catalog,
            provider.GetRequiredService<IActionVisibilityResolver>(),
            CreateDefaultStrategy(),
            provider,
            NullLogger<DefinitionCompilerService>.Instance);
    }

    private static void RegisterCustomInProcessAction(
        IActionCatalog catalog,
        string actionId,
        Func<StateContext, object?, CancellationToken, Task<object?>> execute)
    {
        var lastDot = actionId.LastIndexOf('.');
        var moduleId = lastDot > 0 ? actionId[..lastDot] : "test.module";
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = actionId,
                ModuleId = moduleId,
                Version = "1.0.0",
                TrustLevel = ActionTrustLevel.Trusted,
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Builtin,
            },
            new ActionCatalogEntry(InProcessFactory: _ => new DefaultStateExecutor(execute)));
    }

    /// <summary>
    /// <c>statevia.action.reference.http.request</c> の publication を、スキーマ検証できるよう Catalog に載せる。
    /// </summary>
    /// <param name="catalog">Builtin 登録済みの Catalog。</param>
    private static void RegisterHttpRequestReferenceAction(IActionCatalog catalog)
    {
        var manifest = ModuleManifestReader.Read(Path.Combine(AppContext.BaseDirectory, "HttpReferenceModule")).Manifest!;
        var action = Assert.Single(manifest.Actions);

        catalog.Register(
            new ActionDescriptor
            {
                ActionId = action.ActionId,
                ModuleId = manifest.ModuleId,
                Version = manifest.Version,
                TrustLevel = ActionTrustLevel.Trusted,
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Builtin,
            },
            new ActionCatalogEntry(InProcessFactory: _ => throw new NotSupportedException("コンパイルだけのテストでは実行しない。")),
            action.Publication);
    }

    private static DefinitionCompilerService CreateSutWithCatalog(out IActionCatalog catalog)
    {
        catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        var provider = ActionExecutionTestSupport.CreateProvider(catalog);
        return new DefinitionCompilerService(
            catalog,
            provider.GetRequiredService<IActionVisibilityResolver>(),
            CreateDefaultStrategy(),
            provider,
            NullLogger<DefinitionCompilerService>.Instance);
    }

    /// <summary>
    /// 未登録アクションを含む定義は対象状態名付きで例外になる。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_UnknownAction_ThrowsWithMessage()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: my.vendor.missing
                on:
                  Completed:
                    end: true
            """;

        // Act & Assert
        var ex = Assert.ThrowsAny<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));

        Assert.Contains("Unknown action 'my.vendor.missing'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("state 'A'", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 同一状態にwaitとactionを併記した定義はレベル1検証で失敗する。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_WaitAndActionInSameState_ThrowsLevel1ValidationFailed()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: statevia.action.builtin.execution.noop
                wait:
                  event: E
                on:
                  Completed:
                    end: true
            """;

        // Act & Assert
        var ex = Assert.ThrowsAny<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));

        Assert.Contains("Level 1 validation failed", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// workflow.modules の alias 重複は Loader で失敗する。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_DuplicateModuleAlias_ThrowsOnLoad()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
              modules:
                mail: com.company.mail
                Mail: com.company.other
            states:
              A:
                action: statevia.action.builtin.execution.noop
                on:
                  Completed:
                    end: true
            """;

        // Act & Assert
        var ex = Assert.ThrowsAny<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));

        Assert.Contains("duplicate alias 'mail'", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 同一状態にjoinとactionを併記した定義はレベル1検証で失敗する。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_JoinAndActionInSameState_ThrowsLevel1ValidationFailed()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: statevia.action.builtin.execution.noop
                join:
                  all: [B]
                on:
                  Joined:
                    end: true
              B:
                on:
                  Completed:
                    next: A
            """;

        // Act & Assert
        var ex = Assert.ThrowsAny<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));

        Assert.Contains("Level 1 validation failed", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// waitのみの状態を含む定義は正常にコンパイルされる。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_WaitWithoutAction_Succeeds()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                wait:
                  event: E
                on:
                  Completed:
                    next: End
              End:
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled);
        Assert.Null(compiled.StateExecutorFactory.GetExecutor("A"));
        Assert.Equal("End", compiled.WaitEventRouteTable["A"]["E"].Next);
    }

    /// <summary>上限を入れる前に保存した、256 文字を超える状態名の版は、新しくは保存できないが復元はできる。</summary>
    [Fact]
    public void RestoreFromStoredVersion_StateNameOverLimit_Restores()
    {
        // Arrange
        var svc = CreateSut();
        const string placeholder = "PlaceholderState";
        var longName = new string('s', 300);
        var yaml = $$"""
            workflow:
              name: W
            states:
              ? {{placeholder}}
              : action: statevia.action.builtin.execution.noop
                on:
                  Completed:
                    end: true
            """;
        var (_, compiledJson) = svc.ValidateAndCompile("W", yaml);
        var storedYaml = yaml.Replace(placeholder, longName, StringComparison.Ordinal);
        var storedJson = compiledJson.Replace(placeholder, longName, StringComparison.Ordinal);

        // Act
        var restored = svc.RestoreFromStoredVersion(storedYaml, storedJson);

        // Assert
        Assert.Equal(longName, restored.InitialState);
        Assert.Throws<DefinitionValidationException>(() => svc.ValidateAndCompile("W", storedYaml));
    }

    /// <summary>上限を入れる前に保存した、枝が 65 本の版は、新しくは保存できないが復元はできる。</summary>
    /// <remarks>復元できないと、その版で動いている実行を再開もキャンセルもできなくなる。</remarks>
    [Fact]
    public void RestoreFromStoredVersion_ForkBranchesOverLimit_Restores()
    {
        // Arrange
        var svc = CreateSut();
        var (_, compiledJson) = svc.ValidateAndCompile("W", ForkYaml(64));
        var storedYaml = ForkYaml(65);
        var stored = JsonNode.Parse(compiledJson)!;
        CopyEntries(stored, "Branch63", "Branch64");

        // Act
        var restored = svc.RestoreFromStoredVersion(storedYaml, stored.ToJsonString());

        // Assert
        Assert.Equal(65, restored.ForkTable["Start"].Count);
        Assert.Throws<DefinitionValidationException>(() => svc.ValidateAndCompile("W", storedYaml));
    }

    /// <summary>1 ノードの枝を <paramref name="branchCount"/> 本持つ並列分岐の YAML。</summary>
    private static string ForkYaml(int branchCount)
    {
        const string noop = "    action: statevia.action.builtin.execution.noop\n";
        string[] branches = [.. Enumerable.Range(0, branchCount).Select(static i => $"Branch{i}")];
        var all = string.Join(", ", branches);
        var states = string.Concat(branches.Select(static name =>
            $"  {name}:\n{noop}    on:\n      Completed:\n        next: Join\n"));
        return $"workflow:\n  name: W\nstates:\n  Start:\n{noop}    on:\n      Completed:\n        fork: [{all}]\n"
            + states
            + $"  Join:\n    join:\n      all: [{all}]\n    on:\n      Joined:\n        end: true\n";
    }

    /// <summary>JSON の中で <paramref name="source"/> が現れる所に、同じ内容の <paramref name="added"/> を足す。</summary>
    private static void CopyEntries(JsonNode? node, string source, string added)
    {
        switch (node)
        {
            case JsonObject map:
                foreach (var (_, child) in map.ToArray())
                {
                    CopyEntries(child, source, added);
                }

                if (map.TryGetPropertyValue(source, out var entry))
                {
                    map[added] = entry?.DeepClone();
                }

                break;
            case JsonArray list:
                foreach (var child in list.ToArray())
                {
                    CopyEntries(child, source, added);
                }

                if (list.Any(item => item is JsonValue value && value.TryGetValue<string>(out var text) && text == source))
                {
                    list.Add(added);
                }

                break;
        }
    }

    /// <summary>上限を入れる前に保存した、input が 50 段より深い版は、新しくは保存できないが復元はできる。</summary>
    /// <remarks>復元できないと、その版で動いている実行を再開もキャンセルもできなくなる。</remarks>
    [Fact]
    public void RestoreFromStoredVersion_InputDepthOverLimit_Restores()
    {
        // Arrange
        var svc = CreateSut();
        const string placeholder = "placeholderKey";
        var deepKey = string.Join('.', Enumerable.Repeat('a', 55));
        var yaml = $$"""
            workflow:
              name: W
            states:
              Start:
                action: statevia.action.builtin.execution.noop
                input:
                  {{placeholder}}: x
                on:
                  Completed:
                    end: true
            """;
        var (_, compiledJson) = svc.ValidateAndCompile("W", yaml);
        var storedYaml = yaml.Replace(placeholder, deepKey, StringComparison.Ordinal);
        var storedJson = compiledJson.Replace(placeholder, deepKey, StringComparison.Ordinal);

        // Act
        var restored = svc.RestoreFromStoredVersion(storedYaml, storedJson);

        // Assert
        Assert.Equal("Start", restored.InitialState);
        Assert.Throws<DefinitionValidationException>(() => svc.ValidateAndCompile("W", storedYaml));
    }

    /// <summary>wait.subscribe は実行器と購読表を持ち、JSON 欠落時も YAML から復元する。</summary>
    [Fact]
    public void RestoreFromStoredVersion_WaitSubscribe_RebuildsSubscriptionsWhenJsonOmitsThem()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              Start:
                action: statevia.action.builtin.execution.noop
                on:
                  Completed:
                    next: WaitPaid
              WaitPaid:
                wait:
                  subscribe:
                    - topic: orders.paid
                      next: End
                    - topic: orders.cancelled
                      next: End
              End:
                action: statevia.action.builtin.execution.noop
                on:
                  Completed:
                    end: true
            """;
        var (compiled, compiledJson) = svc.ValidateAndCompile("W", yaml);
        var compiledJsonObject = System.Text.Json.Nodes.JsonNode.Parse(compiledJson)!.AsObject();
        compiledJsonObject.Remove("waitSubscriptions");
        var jsonWithoutSubscriptions = compiledJsonObject.ToJsonString();

        // Act
        var restored = svc.RestoreFromStoredVersion(yaml, jsonWithoutSubscriptions);

        // Assert
        Assert.Null(compiled.StateExecutorFactory.GetExecutor("WaitPaid"));
        Assert.Contains("waitSubscriptions", compiledJson, StringComparison.Ordinal);
        Assert.Equal("orders.paid", compiled.WaitSubscriptions["WaitPaid"][0].Topic);
        Assert.Null(restored.StateExecutorFactory.GetExecutor("WaitPaid"));
        Assert.Equal(2, restored.WaitSubscriptions["WaitPaid"].Count);
        Assert.Equal("orders.paid", restored.WaitSubscriptions["WaitPaid"][0].Topic);
        Assert.Equal("orders.cancelled", restored.WaitSubscriptions["WaitPaid"][1].Topic);
    }

    /// <summary>
    /// action 省略状態は implicit noop（canonical FQCN）としてコンパイルできる。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_ImplicitNoopAction_NormalizesToCanonical()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled.StateExecutorFactory.GetExecutor("A"));
    }

    /// <summary>
    /// builtin 短名 noop は canonical FQCN に正規化されてコンパイルできる。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_BuiltinShortNameNoop_Succeeds()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: statevia.action.builtin.execution.noop
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled.StateExecutorFactory.GetExecutor("A"));
    }

    /// <summary>
    /// 廃止された delay5s を参照する定義はコンパイルできない。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_Delay5sBuiltin_ThrowsUnknownAction()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              Slow:
                action: delay5s
                on:
                  Completed:
                    end: true
            """;

        // Act / Assert
        var ex = Assert.ThrowsAny<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));
        Assert.Contains("delay5s", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 組み込み sleep を参照する定義はコンパイルできる。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_SleepBuiltin_Succeeds()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              Slow:
                action: statevia.action.builtin.execution.sleep
                input:
                  duration: 5s
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled);
        Assert.NotNull(compiled.StateExecutorFactory.GetExecutor("Slow"));
    }

    /// <summary>他テナント所有 Action 参照はコンパイル 422 相当の例外になる。</summary>
    [Fact]
    public void ValidateAndCompile_OtherTenantAction_ThrowsNotVisible()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = "tenant.only.action",
                ModuleId = "test.module",
                Version = "1.0.0",
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Tenant,
                OwnerTenantId = "22222222-2222-2222-2222-222222222222",
            },
            new ActionCatalogEntry(InProcessFactory: _ => DefaultStateExecutor.Create(new NoOpState())));
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: tenant.only.action
                on:
                  Completed:
                    end: true
            """;

        // Act
        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("W", yaml, TestTenantId));

        // Assert
        Assert.Contains("not visible", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// module alias と actionName は Compiler 経由で解決されコンパイルできる。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_ModuleAliasResolvesActionName()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterCustomInProcessAction(
            catalog,
            "com.company.mail.send",
            (_, _, _) => Task.FromResult<object?>(null));
        var yaml = """
            workflow:
              name: W
              modules:
                mail: com.company.mail
            states:
              A:
                action: mail.send
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled.StateExecutorFactory.GetExecutor("A"));
    }

    /// <summary>
    /// 保存済み compiled JSON から定義を復元できる（action 解決込み）。
    /// </summary>
    [Fact]
    public void RestoreFromStoredVersion_RestoresCompiledDefinition()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: statevia.action.builtin.execution.noop
                on:
                  Completed:
                    end: true
            """;
        var (_, compiledJson) = svc.ValidateAndCompile("W", yaml);

        // Act
        var restored = svc.RestoreFromStoredVersion(yaml, compiledJson);

        // Assert
        Assert.NotNull(restored.StateExecutorFactory.GetExecutor("A"));
    }

    /// <summary>保存済み bindings を再解決せず復元する。</summary>
    [Fact]
    public void RestoreFromStoredVersion_UsesStoredBindingsWithoutReResolving()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterModuleVersion(catalog, "demo.module", "echo", "1.0.0");
        RegisterModuleVersion(catalog, "demo.module", "echo", "2.0.0");
        var yaml = """
            workflow:
              name: W
              modules:
                mail: demo.module@2.0.0
            states:
              A:
                action: mail.echo
                on:
                  Completed:
                    end: true
            """;
        var (_, compiledJson) = svc.ValidateAndCompile("W", yaml);
        RegisterModuleVersion(catalog, "demo.module", "echo", "3.0.0");

        // Act
        var restored = svc.RestoreFromStoredVersion(yaml, compiledJson);

        // Assert
        Assert.Equal("2.0.0", restored.StateActionBindings["A"].ResolvedModuleVersion);
        Assert.NotNull(restored.StateExecutorFactory.GetExecutor("A"));
    }

    /// <summary>ピン版が未ロードのときは MigrationRequired 相当エラーになる。</summary>
    [Fact]
    public void RestoreFromStoredVersion_WhenPinnedVersionNotLoaded_ThrowsMigrationRequired()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterModuleVersion(catalog, "demo.module", "echo", "1.0.0");
        var yaml = """
            workflow:
              name: W
              modules:
                mail: demo.module@1.0.0
            states:
              A:
                action: mail.echo
                on:
                  Completed:
                    end: true
            """;
        var (_, compiledJson) = svc.ValidateAndCompile("W", yaml);
        var catalogWithoutPinned = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        RegisterModuleVersion(catalogWithoutPinned, "demo.module", "echo", "2.0.0");
        var provider = ActionExecutionTestSupport.CreateProvider(catalogWithoutPinned);
        var restoreSvc = new DefinitionCompilerService(
            catalogWithoutPinned,
            provider.GetRequiredService<IActionVisibilityResolver>(),
            CreateDefaultStrategy(),
            provider,
            NullLogger<DefinitionCompilerService>.Instance);

        // Act & Assert
        var ex = Assert.Throws<DefinitionMigrationRequiredException>(
            () => restoreSvc.RestoreFromStoredVersion(yaml, compiledJson));

        Assert.Contains("1.0.0", ex.Message, StringComparison.Ordinal);
    }

    private static void RegisterModuleVersion(
        IActionCatalog catalog,
        string moduleId,
        string actionName,
        string version)
    {
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = $"{moduleId}.{actionName}",
                ModuleId = moduleId,
                Version = version,
                TrustLevel = ActionTrustLevel.Trusted,
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Builtin,
            },
            new ActionCatalogEntry(InProcessFactory: _ => new DefaultStateExecutor((_, _, _) => Task.FromResult<object?>(null))));
    }

    /// <summary>
    /// RegisterBuiltinActions に null registry を渡すと ArgumentNullException になる。
    /// </summary>
    [Fact]
    public void RegisterBuiltinActions_NullCatalog_Throws()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => DefinitionCompilerService.RegisterBuiltinActions(null!));
    }

    /// <summary>
    /// 到達不能状態を含む定義は Level2 検証で失敗する。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_UnreachableState_ThrowsLevel2ValidationFailed()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                on:
                  Completed:
                    next: B
              B:
                on:
                  Completed:
                    end: true
              Orphan:
                on:
                  Completed:
                    end: true
            """;

        // Act & Assert
        var ex = Assert.ThrowsAny<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));

        Assert.Contains("Level 2 validation failed", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Wait events 経由で Join を供給する定義はコンパイルできる。</summary>
    [Fact]
    public void ValidateAndCompile_WaitEventsFeedJoin_Succeeds()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: E1
            states:
              Start:
                on:
                  Completed:
                    fork: [Left, Wait2]
              Left:
                on:
                  Completed:
                    next: Join
              Wait2:
                wait:
                  events:
                    Resume: Right
              Right:
                on:
                  Completed:
                    next: Join
              Join:
                join:
                  all: [Left, Wait2]
                on:
                  Joined:
                    next: End
              End:
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("E1", yaml);

        // Assert
        Assert.Equal("Start", compiled.InitialState);
        Assert.Contains("Join", compiled.JoinTable.Keys, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>領域外へ出る Fork 枝は ForkRegion code 付きで失敗する。</summary>
    [Fact]
    public void ValidateAndCompile_EgressWithoutJoin_ThrowsForkRegionCode()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: A2
            states:
              Start:
                on:
                  Completed:
                    fork: [Left, Right]
              Left:
                on:
                  Completed:
                    next: End
              Right:
                on:
                  Completed:
                    next: Join
              Join:
                join:
                  all: [Left, Right]
                on:
                  Joined:
                    next: End
              End:
                on:
                  Completed:
                    end: true
            """;

        // Act
        var ex = Assert.Throws<DefinitionValidationException>(() => svc.ValidateAndCompile("A2", yaml));

        // Assert
        Assert.Contains(ex.Issues, i => i.RuleId == "ForkRegion.EgressWithoutJoin");
    }

    /// <summary>
    /// 登録済みカスタムアクションを参照する定義はコンパイルできる。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_RegisteredCustomAction_Succeeds()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterCustomInProcessAction(
            catalog,
            "my.custom.echo",
            (_, input, _) => Task.FromResult<object?>(input));
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: my.custom.echo
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        var exec = compiled.StateExecutorFactory.GetExecutor("A");
        // Assert
        Assert.NotNull(exec);
    }

    /// <summary>
    /// custom.echo 実行時の出力グラフに Start 時の <c>input</c> が反映される。
    /// </summary>
    [Fact]
    public async Task Start_CustomEchoAction_OutputReflectsInput()
    {
        // Arrange
        var compiler = CreateSutWithCatalog(out var catalog);
        RegisterCustomInProcessAction(
            catalog,
            "my.custom.echo",
            (_, input, _) => Task.FromResult<object?>(input));
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: my.custom.echo
                on:
                  Completed:
                    end: true
            """;
        var (def, _) = compiler.ValidateAndCompile("W", yaml, TestTenantId);

        // Act
        var engine = CreateTestEngine();
        var executionId = engine.Start(def, input: new Dictionary<string, int> { ["x"] = 42 });

        await Task.Delay(200);

        var json = engine.ExportExecutionGraph(executionId);
        // Assert
        Assert.Contains("42", json, StringComparison.Ordinal);
    }

    /// <summary>
    /// ルートに nodes 配列がある場合は NodesWorkflowDefinitionLoader 経由で states に変換されコンパイルできる。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesRoot_Succeeds()
    {
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: N
            nodes:
              - name: start
                type: start
                next: endNode
              - name: endNode
                type: end
            """;

        var (compiled, _) = svc.ValidateAndCompile("N", yaml);

        Assert.NotNull(compiled);
        Assert.Equal("start", compiled.InitialState, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Nodes 形式の action input と edges の when.path に書いた $.sys の CallPath が、
    /// Loader・Level1・Action の input スキーマ検証を通り、compiledJson にそのまま残ること。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesWithSysCallPath_KeepsCallPathInCompiledJson()
    {
        // Arrange
        var catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        RegisterHttpRequestReferenceAction(catalog);
        var svc = CreateSut(catalog);
        var yaml = """
            version: 1
            workflow:
              name: SysCallPath
            nodes:
              - name: start
                type: start
                next: call
              - name: call
                type: action
                action: statevia.action.reference.http.request
                input:
                  url: https://example.com/orders
                  method: GET
                  idempotencyKey: $.sys.now("yyyyMMddHHmmss")
                edges:
                  - to: today
                    when:
                      path: $.sys.utcNow("yyyyMMdd")
                      op: eq
                      value: "20261101"
                  - to: other
              - name: today
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: other
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (compiled, json) = svc.ValidateAndCompile("SysCallPath", yaml);

        // Assert
        Assert.Equal("$.sys.now(\"yyyyMMddHHmmss\")", compiled.StateInputs["call"].Values!["idempotencyKey"].Path);
        Assert.Equal("$.sys.utcNow(\"yyyyMMdd\")", Assert.Single(compiled.ConditionalTransitions["call"]["Completed"].Cases).When.Path);
        using var doc = JsonDocument.Parse(json);
        var storedPath = doc.RootElement
            .GetProperty("stateInputs")
            .GetProperty("call")
            .GetProperty("values")
            .GetProperty("idempotencyKey")
            .GetProperty("path")
            .GetString();
        Assert.Equal("$.sys.now(\"yyyyMMddHHmmss\")", storedPath);
    }

    /// <summary>許可されていない $.sys の CallPath を input に書くと、許可一覧を添えて登録を拒否する。</summary>
    [Fact]
    public void ValidateAndCompile_StatesInputWithInvalidSysCallPath_ThrowsWithAllowedHint()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                input:
                  d: $.sys.today("yyyyMMdd")
                on:
                  Completed:
                    end: true
            """;

        // Act
        var ex = Assert.ThrowsAny<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));

        // Assert
        Assert.Contains("invalid input path for key 'd'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("allowed call paths are", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Nodes の整数 <c>timeout</c> は <c>http.request</c> の整数スキーマを通過する。</summary>
    [Fact]
    public void ValidateAndCompile_NodesHttpRequestIntegerTimeout_Succeeds()
    {
        // Arrange
        var catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        RegisterHttpRequestReferenceAction(catalog);
        var svc = CreateSut(catalog);
        var yaml = """
            version: 1
            workflow:
              name: Http
            nodes:
              - name: start
                type: start
                next: call
              - name: call
                type: action
                action: statevia.action.reference.http.request
                input:
                  url: https://example.com/orders
                  method: GET
                  timeout: 30
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("Http", yaml);

        // Assert
        Assert.NotNull(compiled);
        Assert.Equal(30L, compiled.StateInputs["call"].Values!["timeout"].Literal);
    }

    /// <summary>引用符付きの <c>timeout</c> は整数スキーマで拒否する。</summary>
    [Fact]
    public void ValidateAndCompile_NodesHttpRequestQuotedTimeout_ThrowsSchemaValidationException()
    {
        // Arrange
        var catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        RegisterHttpRequestReferenceAction(catalog);
        var svc = CreateSut(catalog);
        var yaml = """
            version: 1
            workflow:
              name: Http
            nodes:
              - name: start
                type: start
                next: call
              - name: call
                type: action
                action: statevia.action.reference.http.request
                input:
                  url: https://example.com/orders
                  method: GET
                  timeout: "30"
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var ex = Assert.Throws<ActionInputSchemaValidationException>(() => svc.ValidateAndCompile("Http", yaml));

        // Assert
        Assert.Contains(ex.Errors, error =>
            error.JsonPath == "$.input.timeout"
            && error.Message.Contains("integer", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// nodes の fork / join（all MVP）が Engine の join テーブルとして解決される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesForkJoin_Succeeds()
    {
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: ForkJoin
            nodes:
              - name: start
                type: start
                next: fork1
              - name: fork1
                type: fork
                branches: [b1, b2]
              - name: b1
                type: action
                action: statevia.action.builtin.execution.noop
                next: join1
              - name: b2
                type: action
                action: statevia.action.builtin.execution.noop
                next: join1
              - name: join1
                type: join
                mode: all
                next: endNode
              - name: endNode
                type: end
            """;

        var (compiled, _) = svc.ValidateAndCompile("ForkJoin", yaml);

        Assert.NotNull(compiled.JoinTable);
        Assert.True(compiled.JoinTable.TryGetValue("join1", out var joinAll));
        Assert.Contains("b1", joinAll, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("b2", joinAll, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// nodes の単一無条件 edges は next と等価に扱われ、next と併記時は同一先のみ受理する。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesSingleUnconditionalEdge_EquivalentToNext_Succeeds()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: EdgeNextEquiv
            nodes:
              - name: start
                type: start
                next: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
                edges:
                  - to: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("EdgeNextEquiv", yaml);

        // Assert
        Assert.NotNull(compiled);
    }

    /// <summary>
    /// start ノードが next ではなく単一無条件 edges のみを持つ場合でも受理される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesStartWithEdgesOnly_Succeeds()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: StartEdgesOnly
            nodes:
              - name: start
                type: start
                edges:
                  - to: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("StartEdgesOnly", yaml);

        // Assert
        Assert.NotNull(compiled);
        Assert.Equal("start", compiled.InitialState, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// nodes の next と単一無条件 edges の遷移先が不一致のときは ArgumentException。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesNextAndUnconditionalEdgeMismatch_ThrowsArgumentException()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: EdgeNextMismatch
            nodes:
              - name: start
                type: start
                next: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
                edges:
                  - to: b
              - name: b
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: endNode
                type: end
            """;

        // Act & Assert
        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("EdgeNextMismatch", yaml));

        Assert.Contains("must match", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// nodes の条件付き edges は on.Completed の cases/default に正規化され Level1 を通過する。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesConditionalEdges_NormalizesToCasesDefault_Succeeds()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: ConditionalEdges
            nodes:
              - name: start
                type: start
                next: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                edges:
                  - to: high
                    when:
                      path: $.x
                      op: gt
                      value: 0
                    order: 10
                  - to: low
                    when:
                      path: $.x
                      op: lte
                      value: 0
                    order: 20
                  - to: low
              - name: high
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: low
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("ConditionalEdges", yaml);

        // Assert
        Assert.NotNull(compiled);
    }

    /// <summary>
    /// nodes の action.error は on.Failed.next へ変換される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesActionError_AddsOnFailedTransition_Succeeds()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: FailedPath
            nodes:
              - name: start
                type: start
                next: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
                error: failedHandler
              - name: failedHandler
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("FailedPath", yaml);

        // Assert
        Assert.NotNull(compiled);
        Assert.True(compiled.Transitions.TryGetValue("a", out var byFact));
        Assert.Equal("failedHandler", byFact["Failed"].Next);
    }

    /// <summary>
    /// nodes の action.error が { id } 形式でも正規化され on.Failed.next に変換される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesActionErrorObject_NormalizesAndCompiles()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: FailedPathObj
            nodes:
              - name: start
                type: start
                next: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
                error:
                  name: failedHandler
              - name: failedHandler
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("FailedPathObj", yaml);

        // Assert
        Assert.NotNull(compiled);
        Assert.Equal("failedHandler", compiled.Transitions["a"]["Failed"].Next);
    }

    /// <summary>
    /// wait ノードで error を指定した定義は拒否される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesErrorOnWait_ThrowsArgumentException()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: ErrorOnWait
            nodes:
              - name: start
                type: start
                next: wait1
              - name: wait1
                type: wait
                event: resume
                next: endNode
                error: endNode
              - name: endNode
                type: end
            """;

        // Act & Assert
        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("ErrorOnWait", yaml));
        Assert.Contains("'error' is not supported", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// action.error が自己参照を指す定義は拒否される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesActionErrorSelfReference_ThrowsArgumentException()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: ErrorSelf
            nodes:
              - name: start
                type: start
                next: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
                error: a
              - name: endNode
                type: end
            """;

        // Act & Assert
        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("ErrorSelf", yaml));
        Assert.Contains("self-reference", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// action.error が未定義ノードを指す定義は拒否される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesActionErrorUnknownTarget_ThrowsArgumentException()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: ErrorUnknown
            nodes:
              - name: start
                type: start
                next: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
                error: missing
              - name: endNode
                type: end
            """;

        // Act & Assert
        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("ErrorUnknown", yaml));
        Assert.Contains("references unknown name", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// コンパイル結果 JSON に conditionalTransitions と stateInputs が含まれる（条件遷移の診断を graph に含める）。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_CompiledJson_IncludesConditionalTransitionsAndStateInputs()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: ConditionalEdges
            nodes:
              - name: start
                type: start
                next: a
              - name: a
                type: action
                action: statevia.action.builtin.execution.noop
                edges:
                  - to: high
                    when:
                      path: $.x
                      op: gt
                      value: 0
                    order: 10
                  - to: low
                    when:
                      path: $.x
                      op: lte
                      value: 0
                    order: 20
                  - to: low
              - name: high
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: low
                type: action
                action: statevia.action.builtin.execution.noop
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (_, json) = svc.ValidateAndCompile("ConditionalEdges", yaml);

        // Assert
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("name", out var name));
        Assert.False(root.TryGetProperty("Name", out _));
        Assert.Equal("ConditionalEdges", name.GetString());
        Assert.True(root.TryGetProperty("conditionalTransitions", out var ct));
        Assert.False(root.TryGetProperty("ConditionalTransitions", out _));
        Assert.Equal(JsonValueKind.Object, ct.ValueKind);
        Assert.True(ct.EnumerateObject().Any());
        Assert.True(root.TryGetProperty("stateInputs", out var si));
        Assert.False(root.TryGetProperty("StateInputs", out _));
        Assert.Equal(JsonValueKind.Object, si.ValueKind);
        Assert.True(root.TryGetProperty("stateOutputs", out var so));
        Assert.False(root.TryGetProperty("StateOutputs", out _));
        Assert.Equal(JsonValueKind.Object, so.ValueKind);
    }

    /// <summary>
    /// states 形式で action を持つ状態の <c>output</c> が、compiledJson の <c>stateOutputs</c> に状態名 → パスとして載ること。
    /// Action 名の正規化で <c>output</c> が落ちていた不具合の回帰。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_StatesActionWithOutput_WritesStateOutputs()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: statevia.action.builtin.execution.noop
                output: $.vars.order
                on:
                  Completed:
                    next: B
              B:
                input:
                  orderId: $.vars.order.orderId
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, json) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.Equal("$.vars.order", compiled.StateOutputs["A"]);
        Assert.False(compiled.StateOutputs.ContainsKey("B"));
        using var doc = JsonDocument.Parse(json);
        var stateOutputs = doc.RootElement.GetProperty("stateOutputs");
        Assert.Equal("$.vars.order", stateOutputs.GetProperty("A").GetString());
    }

    /// <summary>
    /// nodes 形式の action ノードの <c>output</c> が、compiledJson の <c>stateOutputs</c> にノード名 → パスとして載ること。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesActionWithOutput_WritesStateOutputs()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: NodesOutput
            nodes:
              - name: start
                type: start
                next: order.receive
              - name: order.receive
                type: action
                action: statevia.action.builtin.execution.noop
                output: $.vars.order
                next: endNode
              - name: endNode
                type: end
            """;

        // Act
        var (compiled, json) = svc.ValidateAndCompile("NodesOutput", yaml);

        // Assert
        Assert.Equal("$.vars.order", compiled.StateOutputs["order.receive"]);
        using var doc = JsonDocument.Parse(json);
        var stateOutputs = doc.RootElement.GetProperty("stateOutputs");
        Assert.Equal("$.vars.order", stateOutputs.GetProperty("order.receive").GetString());
    }

    /// <summary>
    /// <c>$.vars</c> 以外を指す <c>output</c> は、Action 名の正規化を経ても Level 1 検証で拒否されること。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_ActionOutputOutsideVars_ThrowsLevel1ValidationFailed()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: statevia.action.builtin.execution.noop
                output: $.states.A
                on:
                  Completed:
                    end: true
            """;

        // Act & Assert
        var ex = Assert.ThrowsAny<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));

        Assert.Contains("Level 1 validation failed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("output", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// nodes の noop で Start 時の <c>input</c> が伝播するとき、<c>$.eligible eq true</c> がマッチすること（公式サンプル相当）。
    /// </summary>
    [Fact]
    public async Task ValidateAndCompile_NodesEligibleEqTrueWithJsonInput_ResolvesMatchedCase()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: CustomerOrderParallel
              id: sample.customer.order.parallel
            nodes:
              - name: order.start
                type: start
                next: order.preflight
              - name: order.preflight
                type: action
                action: statevia.action.builtin.execution.noop
                edges:
                  - to: order.validate
                    when:
                      path: $.states['order.preflight'].output.eligible
                      op: eq
                      value: true
                    order: 10
                  - to: order.reject.notify
              - name: order.validate
                type: action
                action: statevia.action.builtin.execution.noop
                next: order.end
              - name: order.reject.notify
                type: action
                action: statevia.action.builtin.execution.noop
                next: order.end
              - name: order.end
                type: end
            """;

        var (compiled, _) = svc.ValidateAndCompile("CustomerOrderParallel", yaml);
        using var engine = CreateTestEngine(maxParallelism: 1);
        using var inputDoc = JsonDocument.Parse("""{"eligible":true,"shared":{"orderId":"ORD-1001"}}""");

        // Act
        var executionId = engine.Start(compiled, null, inputDoc.RootElement);
        await Task.Delay(400);
        var graphJson = engine.ExportExecutionGraph(executionId);

        // Assert
        using var graphDoc = JsonDocument.Parse(graphJson);
        var preflightNode = graphDoc.RootElement.GetProperty("nodes").EnumerateArray()
            .First(n =>
                string.Equals(n.GetProperty("nodeName").GetString(), "order.preflight", StringComparison.Ordinal));
        Assert.True(preflightNode.TryGetProperty("conditionRouting", out var routing));
        Assert.Equal(ConditionRoutingResolutions.MatchedCase, routing.GetProperty("resolution").GetString());
        Assert.Equal(0, routing.GetProperty("matchedCaseIndex").GetInt32());
    }

    /// <summary>
    /// nodes 配列と states オブジェクトの併存は nodes と states の判別に従い ArgumentException。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesAndStatesBoth_ThrowsArgumentException()
    {
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: X
            nodes:
              - name: a
                type: start
                next: b
            states:
              A:
                on:
                  Completed:
                    end: true
            """;

        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("X", yaml));

        Assert.Contains("both", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// states 形式の input で ${...} テンプレートは拒否される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_StatesInputTemplate_ThrowsArgumentException()
    {
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: S
            states:
              A:
                action: statevia.action.builtin.execution.noop
                input: ${input.orderId}
                on:
                  Completed:
                    end: true
            """;

        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("S", yaml));
        Assert.Contains("${...}", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// nodes 形式の action.input で不正な $. パスは拒否される。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NodesInputInvalidPath_ThrowsArgumentException()
    {
        var svc = CreateSut();
        var yaml = """
            version: 1
            workflow:
              name: N
            nodes:
              - name: start
                type: start
                next: act
              - name: act
                type: action
                action: statevia.action.builtin.execution.noop
                input:
                  orderId: $.input.-orderId
                next: endNode
              - name: endNode
                type: end
            """;

        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("N", yaml));
        Assert.Contains("invalid input path", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>sleep action の必須 input 欠落は schema 検証で失敗する。</summary>
    [Fact]
    public void ValidateAndCompile_SleepMissingRequiredInput_ThrowsSchemaValidationException()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              Call:
                action: statevia.action.builtin.execution.sleep
                input:
                  extra: true
                on:
                  Completed:
                    end: true
            """;

        // Act
        var ex = Assert.Throws<ActionInputSchemaValidationException>(() => svc.ValidateAndCompile("W", yaml));

        // Assert
        Assert.Contains(ex.Errors, error => error.JsonPath == "$.input.duration");
        Assert.Contains(ex.Errors, error => error.ActionId == WellKnownActionIds.Sleep);
        Assert.Contains(ex.Errors, error => error.State == "Call");
    }

    /// <summary>sleep action の未知 input プロパティは schema 検証で失敗する。</summary>
    [Fact]
    public void ValidateAndCompile_SleepUnknownInputProperty_ThrowsSchemaValidationException()
    {
        // Arrange
        var svc = CreateSut();
        var yaml = """
            workflow:
              name: W
            states:
              Call:
                action: statevia.action.builtin.execution.sleep
                input:
                  duration: 1s
                  extra: true
                on:
                  Completed:
                    end: true
            """;

        // Act
        var ex = Assert.Throws<ActionInputSchemaValidationException>(() => svc.ValidateAndCompile("W", yaml));

        // Assert
        Assert.Contains(ex.Errors, error => error.JsonPath == "$.input.extra");
    }

    /// <summary>Publication 未登録 custom action は warning モードで compile 成功する。</summary>
    [Fact]
    public void ValidateAndCompile_CustomActionWithoutPublication_SucceedsWithWarningMode()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterCustomInProcessAction(
            catalog,
            "test.module.noschema",
            (_, _, _) => Task.FromResult<object?>(null));
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: test.module.noschema
                input:
                  anything: goes
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled);
    }

    /// <summary>strict モードでは Publication 未登録 action を拒否する。</summary>
    [Fact]
    public void ValidateAndCompile_CustomActionWithoutPublication_WhenStrict_ThrowsSchemaValidationException()
    {
        // Arrange
        var previous = ActionInputSchemaValidationOptions.RequireSchemaForUnpublishedActions;
        ActionInputSchemaValidationOptions.RequireSchemaForUnpublishedActions = true;
        try
        {
            var svc = CreateSutWithCatalog(out var catalog);
            RegisterCustomInProcessAction(
                catalog,
                "test.module.strict",
                (_, _, _) => Task.FromResult<object?>(null));
            var yaml = """
                workflow:
                  name: W
                states:
                  A:
                    action: test.module.strict
                    on:
                      Completed:
                        end: true
                """;

            // Act
            var ex = Assert.Throws<ActionInputSchemaValidationException>(() => svc.ValidateAndCompile("W", yaml));

            // Assert
            Assert.Contains(ex.Errors, error => error.JsonPath == "$.input");
            Assert.Equal("test.module.strict", ex.Errors[0].ActionId);
        }
        finally
        {
            ActionInputSchemaValidationOptions.RequireSchemaForUnpublishedActions = previous;
        }
    }

    /// <summary>Tenant Module action は publication 未登録で compile error になる。</summary>
    [Fact]
    public void ValidateAndCompile_TenantModuleActionWithoutPublication_ThrowsSchemaValidationException()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = "test.module.nopub",
                ModuleId = "test.module",
                Version = "1.0.0",
                TrustLevel = ActionTrustLevel.Community,
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Tenant,
                OwnerTenantId = TestTenantId.ToString("D"),
            },
            new ActionCatalogEntry(InProcessFactory: _ => DefaultStateExecutor.Create(new NoOpState())));
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: test.module.nopub
                on:
                  Completed:
                    end: true
            """;

        // Act
        var ex = Assert.Throws<ActionInputSchemaValidationException>(() => svc.ValidateAndCompile("W", yaml));

        // Assert
        Assert.Contains(ex.Errors, error => error.ActionId == "test.module.nopub");
    }

    /// <summary>Builtin noop は publication なしでも compile 成功する。</summary>
    [Fact]
    public void ValidateAndCompile_BuiltinNoop_StillSucceedsWithoutExplicitPublicationCheck()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out _);
        var yaml = """
            workflow:
              name: W
            states:
              A:
                action: statevia.action.builtin.execution.noop
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled);
    }

    /// <summary>ネスト schema にドットキー input を指定すると compile 成功する。</summary>
    [Fact]
    public void ValidateAndCompile_NestedInputWithDottedKeys_Succeeds()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterNestedShipTestAction(catalog);
        var yaml = """
            workflow:
              name: W
            states:
              Ship:
                action: test.module.nestedship
                input:
                  ship.address: 東京都
                  ship.contact.email: a@example.com
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled.StateExecutorFactory.GetExecutor("Ship"));
    }

    /// <summary>
    /// ネスト map の中のパス式は schema 検証を通り、compiled JSON の stateInputs にフラットな path エントリとして残る。
    /// </summary>
    [Fact]
    public void ValidateAndCompile_NestedMapWithPath_StoresFlatPathEntry()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterNestedShipTestAction(catalog);
        var yaml = """
            workflow:
              name: W
            states:
              Ship:
                action: test.module.nestedship
                input:
                  ship:
                    address: $.input.address
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (_, json) = svc.ValidateAndCompile("W", yaml);

        // Assert
        using var doc = JsonDocument.Parse(json);
        var values = doc.RootElement.GetProperty("stateInputs").GetProperty("Ship").GetProperty("values");
        Assert.Equal("$.input.address", values.GetProperty("ship.address").GetProperty("path").GetString());
        Assert.False(values.TryGetProperty("ship", out _));
    }

    /// <summary>
    /// 同じ論理ツリーをネスト map とドットキーで書いた定義は、実行時に Action へ同じ input を渡し、パスも評価される。
    /// </summary>
    [Fact]
    public async Task Start_NestedMapAndDottedKeys_PassSameEvaluatedInput()
    {
        // Arrange
        const string nestedYaml = """
            workflow:
              name: W
            states:
              A:
                action: my.custom.capture
                input:
                  body:
                    orderId: $.input.orderId
                    currency: JPY
                    meta:
                      day: $.input.day
                on:
                  Completed:
                    end: true
            """;
        const string dottedYaml = """
            workflow:
              name: W
            states:
              A:
                action: my.custom.capture
                input:
                  body.orderId: $.input.orderId
                  body.currency: JPY
                  body.meta.day: $.input.day
                on:
                  Completed:
                    end: true
            """;
        var workflowInput = new Dictionary<string, object?> { ["orderId"] = "ORD-1", ["day"] = "20261102" };

        // Act
        var nestedInput = await RunAndCaptureInputJsonAsync(nestedYaml, workflowInput);
        var dottedInput = await RunAndCaptureInputJsonAsync(dottedYaml, workflowInput);

        // Assert
        Assert.Equal(dottedInput, nestedInput);
        using var doc = JsonDocument.Parse(nestedInput);
        var body = doc.RootElement.GetProperty("body");
        Assert.Equal("ORD-1", body.GetProperty("orderId").GetString());
        Assert.Equal("JPY", body.GetProperty("currency").GetString());
        Assert.Equal("20261102", body.GetProperty("meta").GetProperty("day").GetString());
    }

    /// <summary>input を JSON にして記録する Action で YAML を実行し、記録した input を返す。</summary>
    /// <param name="yaml">状態 A が <c>my.custom.capture</c> を使う定義。</param>
    /// <param name="workflowInput">ワークフロー開始 input。</param>
    /// <returns>状態 A に渡った input の JSON。</returns>
    private static async Task<string> RunAndCaptureInputJsonAsync(string yaml, object workflowInput)
    {
        var captured = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var compiler = CreateSutWithCatalog(out var catalog);
        RegisterCustomInProcessAction(
            catalog,
            "my.custom.capture",
            (_, input, _) =>
            {
                captured.TrySetResult(JsonSerializer.Serialize(input));
                return Task.FromResult<object?>(null);
            });
        var (definition, _) = compiler.ValidateAndCompile("W", yaml, TestTenantId);
        var engine = CreateTestEngine();
        engine.Start(definition, input: workflowInput);
        return await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>ネスト schema にネスト map input を指定すると compile 成功する。</summary>
    [Fact]
    public void ValidateAndCompile_NestedInputWithNestedMap_Succeeds()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterNestedShipTestAction(catalog);
        var yaml = """
            workflow:
              name: W
            states:
              Ship:
                action: test.module.nestedship
                input:
                  ship:
                    address: 東京都
                    contact:
                      email: a@example.com
                on:
                  Completed:
                    end: true
            """;

        // Act
        var (compiled, _) = svc.ValidateAndCompile("W", yaml);

        // Assert
        Assert.NotNull(compiled.StateExecutorFactory.GetExecutor("Ship"));
    }

    /// <summary>ネスト必須欠落は階層 jsonPath で schema 検証失敗する。</summary>
    [Fact]
    public void ValidateAndCompile_NestedRequiredMissing_ThrowsSchemaValidationException()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterNestedShipTestAction(catalog);
        var yaml = """
            workflow:
              name: W
            states:
              Ship:
                action: test.module.nestedship
                input:
                  ship.contact.email: a@example.com
                on:
                  Completed:
                    end: true
            """;

        // Act
        var ex = Assert.Throws<ActionInputSchemaValidationException>(() => svc.ValidateAndCompile("W", yaml));

        // Assert
        Assert.Contains(ex.Errors, error => error.JsonPath == "$.input.ship.address");
    }

    /// <summary>スカラーとドットキー子の競合は、schema 検証の前に Loader が拒否する。</summary>
    [Fact]
    public void ValidateAndCompile_NestedInputNormalizationConflict_ThrowsOnLoad()
    {
        // Arrange
        var svc = CreateSutWithCatalog(out var catalog);
        RegisterNestedShipTestAction(catalog);
        var yaml = """
            workflow:
              name: W
            states:
              Ship:
                action: test.module.nestedship
                input:
                  ship: scalar-conflict
                  ship.address: 東京都
                on:
                  Completed:
                    end: true
            """;

        // Act
        var ex = Assert.Throws<ArgumentException>(() => svc.ValidateAndCompile("W", yaml));

        // Assert
        Assert.Contains("input key 'ship' conflicts with 'ship.address'.", ex.Message, StringComparison.Ordinal);
    }

    private static void RegisterNestedShipTestAction(IActionCatalog catalog)
    {
        const string actionId = "test.module.nestedship";
        using var inputSchema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "ship": {
                  "type": "object",
                  "required": ["address"],
                  "additionalProperties": false,
                  "properties": {
                    "address": {
                      "type": "string",
                      "x-statevia-valueKind": "literalOrPath"
                    },
                    "contact": {
                      "type": "object",
                      "additionalProperties": false,
                      "properties": {
                        "email": {
                          "type": "string",
                          "format": "email"
                        }
                      }
                    }
                  }
                }
              }
            }
            """);
        using var outputSchema = JsonDocument.Parse("""{"type":"object"}""");
        var publication = new Statevia.Core.Actions.Abstractions.Publication.ActionPublication(
            new Statevia.Core.Actions.Abstractions.Publication.ActionDescriptor(
                actionId,
                "1.0.0",
                "Nested Ship Test",
                Category: "Test"),
            new Statevia.Core.Actions.Abstractions.Publication.ActionSchemaBundle(
                JsonDocument.Parse(inputSchema.RootElement.GetRawText()),
                JsonDocument.Parse(outputSchema.RootElement.GetRawText())),
            new Statevia.Core.Actions.Abstractions.Publication.ActionUiMetadata(
                FieldOrder: ["ship"],
                Fields: new Dictionary<string, Statevia.Core.Actions.Abstractions.Publication.ActionFieldUiHints>
                {
                    ["ship"] = new Statevia.Core.Actions.Abstractions.Publication.ActionFieldUiHints(
                        LabelKey: $"{actionId}.ui.fields.ship.label"),
                    ["ship.address"] = new Statevia.Core.Actions.Abstractions.Publication.ActionFieldUiHints(
                        LabelKey: $"{actionId}.ui.fields.ship.address.label"),
                }));

        catalog.Register(
            new ActionDescriptor
            {
                ActionId = actionId,
                ModuleId = "test.module",
                Version = "1.0.0",
                TrustLevel = ActionTrustLevel.Trusted,
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Builtin,
            },
            new ActionCatalogEntry(InProcessFactory: _ => DefaultStateExecutor.Create(new NoOpState())),
            publication);
    }

    /// <summary>bindings 付き Nodes サンプルは登録でき、InProcess 実行では参照を渡す前に action.binding.rejected で失敗する。</summary>
    [Fact]
    public async Task ValidateAndCompile_ActionBindingsSample_RegistersAndRejectsInProcess()
    {
        // Arrange
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", ".."));
        var samplePath = Path.Combine(repoRoot, "docs", "samples", "ui-action-bindings.yaml");
        Assert.True(File.Exists(samplePath), samplePath);
        var svc = CreateSut();
        var yaml = await File.ReadAllTextAsync(samplePath);
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-bindings",
            StateName = "flow.query",
        };

        // Act
        var (compiled, _) = svc.ValidateAndCompile("ActionBindingsSample", yaml);
        var executor = compiled.StateExecutorFactory.GetExecutor("flow.query");
        var exception = await Assert.ThrowsAsync<StateExecutionFailedException>(() =>
            executor!.ExecuteAsync(ctx, null, CancellationToken.None));

        // Assert
        Assert.NotNull(executor);
        Assert.Equal("action.binding.rejected", exception.Failure.Code);
        Assert.Empty(exception.Failure.Arguments);
        Assert.DoesNotContain("order-page-size", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// bindings 付きサンプルを InProcess で実行すると、グラフの失敗ノードに公開コードだけが残り、
    /// 実行ビューのノードにも同じコードが載る。内部の英文と参照名はどちらにも出ない。
    /// </summary>
    [Fact]
    public async Task Start_ActionBindingsSampleInProcess_GraphAndViewCarryPublicFailureCode()
    {
        // Arrange
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", ".."));
        var yaml = await File.ReadAllTextAsync(Path.Combine(repoRoot, "docs", "samples", "ui-action-bindings.yaml"));
        var (compiled, _) = CreateSut().ValidateAndCompile("ActionBindingsSample", yaml);
        var engine = CreateTestEngine();

        // Act
        var executionId = engine.Start(compiled);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (engine.GetSnapshot(executionId) is not { IsFailed: true, ActiveStates.Count: 0 })
        {
            Assert.True(stopwatch.ElapsedMilliseconds < 5000, "Execution did not fail within the timeout.");
            await Task.Delay(20);
        }

        var graphJson = engine.ExportExecutionGraph(executionId);
        var viewNode = ExecutionViewMapper.MapNodes(graphJson).Single(node => node.NodeName == "flow.query");

        // Assert
        using (var document = JsonDocument.Parse(graphJson))
        {
            var graphNode = document.RootElement.GetProperty("nodes").EnumerateArray()
                .Single(node => node.GetProperty("nodeName").GetString() == "flow.query");
            Assert.Equal("action.binding.rejected", graphNode.GetProperty("failure").GetProperty("code").GetString());
        }

        Assert.Equal("FAILED", viewNode.Status);
        Assert.Equal("action.binding.rejected", viewNode.Failure!.Code);
        Assert.Empty(viewNode.Failure.Arguments);
        Assert.DoesNotContain("Bindings are not available", graphJson, StringComparison.Ordinal);
        Assert.DoesNotContain("order-page-size", graphJson, StringComparison.Ordinal);
    }

    /// <summary>docs/samples にある公式サンプルは、すべて定義の検証を通る。</summary>
    [Fact]
    public void ValidateAndCompile_AllSampleYamls_Succeed()
    {
        // Arrange
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", ".."));
        var samplePaths = Directory.GetFiles(Path.Combine(repoRoot, "docs", "samples"), "*.yaml");
        var svc = CreateSut();

        // Act
        var failures = samplePaths
            .Select(path => (Name: Path.GetFileName(path), Error: Record.Exception(() => svc.ValidateAndCompile("Sample", File.ReadAllText(path)))))
            .Where(static x => x.Error is not null)
            .Select(static x => $"{x.Name}: {x.Error!.Message}")
            .ToArray();

        // Assert
        Assert.NotEmpty(samplePaths);
        Assert.Empty(failures);
    }

    /// <summary>入れ子 workflow の公式サンプル YAML が nodes としてコンパイルできる。</summary>
    [Fact]
    public void ValidateAndCompile_NestedWorkflowSampleYamls_Succeeds()
    {
        // Arrange
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", ".."));
        var parentPath = Path.Combine(repoRoot, "docs", "samples", "ui-nested-workflow-parent.yaml");
        var childPath = Path.Combine(repoRoot, "docs", "samples", "ui-nested-workflow-child.yaml");
        Assert.True(File.Exists(parentPath), parentPath);
        Assert.True(File.Exists(childPath), childPath);
        var svc = CreateSut();

        // Act
        var (parentCompiled, _) = svc.ValidateAndCompile("NestedWorkflowParentSample", File.ReadAllText(parentPath));
        var (childCompiled, _) = svc.ValidateAndCompile("NestedWorkflowChildSample", File.ReadAllText(childPath));

        // Assert
        Assert.True(parentCompiled.WaitEventRouteTable["nest.wait.child"].ContainsKey("ChildCompleted"));
        Assert.True(parentCompiled.WaitEventRouteTable["nest.wait.child"].ContainsKey("ChildFailed"));
        Assert.Equal("nest.after.ok", parentCompiled.WaitEventRouteTable["nest.wait.child"]["ChildCompleted"].Next);
        Assert.Contains("nest.start.child", parentCompiled.StateActionBindings.Keys);
        Assert.Contains("child.work", childCompiled.StateActionBindings.Keys);
    }

}


