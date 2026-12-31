using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Modules.Manifests;
using System.Reflection;

namespace Statevia.Infrastructure.Modules.Tests.Manifests;

/// <summary><see cref="ActionEntrypointResolver"/> の単体テスト。</summary>
public sealed class ActionEntrypointResolverTests
{
    private const string TestAssembly = "TestActionModule.dll";
    private const string TestNamespace = "Statevia.Tests.Fixtures.ActionModules.TestActionModule";

    /// <summary>テスト用 Module の <c>RecordingState</c> が、生成された回数を残すキー。</summary>
    private const string ConstructionCountKey = "Statevia.Tests.RecordingState.ConstructionCount";

    private static int ConstructionCount => AppContext.GetData(ConstructionCountKey) as int? ?? 0;

    /// <summary>internal の型でも起動口にできる。</summary>
    [Fact]
    public async Task Resolve_WhenStateIsInternal_ReturnsWorkingFactory()
    {
        // Arrange
        var resolution = CreateResolver().Resolve(Entrypoint("EchoState"));

        // Act
        var output = await ExecuteAsync(resolution, "hello");

        // Assert
        Assert.Equal("hello", output);
    }

    /// <summary>確かめるだけでは型を生成せず、ファクトリを呼ぶたびに 1 つ生成する。</summary>
    [Fact]
    public void Resolve_CreatesInstanceOnlyWhenFactoryIsCalled()
    {
        // Arrange
        var before = ConstructionCount;

        // Act
        var resolution = CreateResolver().Resolve(Entrypoint("RecordingState"));
        var afterResolve = ConstructionCount;
        _ = resolution.ExecutorFactory!(null!);
        _ = resolution.ExecutorFactory(null!);
        var afterFactory = ConstructionCount;

        // Assert
        Assert.Equal(before, afterResolve);
        Assert.Equal(before + 2, afterFactory);
    }

    /// <summary>同じ assembly を指す Action は、1 度だけ load した同じ assembly を使う。</summary>
    [Fact]
    public async Task Resolve_WhenActionsShareAssembly_LoadsAssemblyOnce()
    {
        // Arrange
        var resolver = CreateResolver();

        // Act
        var first = await ExecuteAsync(resolver.Resolve(Entrypoint("RecordingState")), null);
        var second = await ExecuteAsync(resolver.Resolve(Entrypoint("TypedState")), "input");

        // Assert
        Assert.Same(Assert.IsAssignableFrom<Assembly>(first), second);
    }

    /// <summary>コンストラクタの例外は、別の例外に包まずに呼び出し元へ返す。</summary>
    [Fact]
    public void ExecutorFactory_WhenConstructorThrows_PropagatesOriginalException()
    {
        // Arrange
        var resolution = CreateResolver().Resolve(Entrypoint("ThrowingConstructorState"));

        // Act
        var exception = Record.Exception(() => resolution.ExecutorFactory!(null!));

        // Assert
        Assert.Equal("constructor failed", Assert.IsType<InvalidOperationException>(exception).Message);
    }

    /// <summary>型の契約を満たさない起動口は、理由を付けて拒否する。</summary>
    [Theory]
    [InlineData("NotAState", ActionEntrypointRejection.StateContractMismatch)]
    [InlineData("TwoContractsState", ActionEntrypointRejection.StateContractMismatch)]
    [InlineData("AbstractState", ActionEntrypointRejection.NotConcreteClass)]
    [InlineData("OpenGenericState`1", ActionEntrypointRejection.NotConcreteClass)]
    [InlineData("InternalConstructorState", ActionEntrypointRejection.MissingPublicConstructor)]
    [InlineData("NoSuchState", ActionEntrypointRejection.TypeNotFound)]
    [InlineData("OpenGenericState`1[[System.String]]", ActionEntrypointRejection.InvalidTypeName)]
    public void Resolve_WhenTypeContractIsNotMet_Rejects(string typeName, ActionEntrypointRejection expected)
    {
        // Act
        var resolution = CreateResolver().Resolve(Entrypoint(typeName));

        // Assert
        Assert.False(resolution.IsResolved);
        Assert.Equal(expected, resolution.Rejection);
    }

    /// <summary>深く入れ子にした型名は、.NET の型名の解析に渡さずに拒否する。渡すとスタックを使い切ってプロセスが落ちる。</summary>
    [Fact]
    public void Resolve_WhenTypeNameIsDeeplyNested_RejectsWithoutParsing()
    {
        // Arrange
        const int depth = 200_000;
        var typeName = $"{string.Concat(Enumerable.Repeat("A[[", depth))}A{string.Concat(Enumerable.Repeat("]]", depth))}";

        // Act
        var resolution = CreateResolver().Resolve(new DotnetActionEntrypoint(TestAssembly, typeName));

        // Assert
        Assert.Equal(ActionEntrypointRejection.InvalidTypeName, resolution.Rejection);
    }

    /// <summary>テスト用 Module の Manifest に書いた起動口を、配置後の DLL 名で解決した結果は、型の契約どおりになる。</summary>
    [Theory]
    [InlineData("TestActionModule", "test.module.dll", null)]
    [InlineData("MalformedActionModule", "malformed.module.dll", null)]
    [InlineData("PrivateCtorActionModule", "private.ctor.dll", ActionEntrypointRejection.MissingPublicConstructor)]
    public void Resolve_WhenFixtureIsDeployed_MatchesManifest(
        string fixture,
        string deployedFileName,
        ActionEntrypointRejection? expected)
    {
        // Arrange
        // load した DLL は解放できないので、一時ディレクトリは消さない。
        var fixtureDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture);
        var moduleDirectory = Directory.CreateTempSubdirectory("statevia-entrypoint-test-").FullName;
        File.Copy(Path.Combine(fixtureDirectory, $"{fixture}.dll"), Path.Combine(moduleDirectory, deployedFileName));
        var action = Assert.Single(ModuleManifestReader.Read(fixtureDirectory).Manifest!.Actions);

        // Act
        var resolution = new ActionEntrypointResolver(moduleDirectory).Resolve(action.Execution.Entrypoint);

        // Assert
        Assert.Equal(expected, resolution.Rejection);
    }

    /// <summary>コンストラクタが private の起動口は拒否する。</summary>
    [Fact]
    public void Resolve_WhenConstructorIsPrivate_Rejects()
    {
        // Arrange
        var resolver = CreateResolver("PrivateCtorActionModule");
        var entrypoint = new DotnetActionEntrypoint(
            "PrivateCtorActionModule.dll",
            "Statevia.Tests.Fixtures.ActionModules.PrivateCtorActionModule.PrivateCtorState");

        // Act
        var resolution = resolver.Resolve(entrypoint);

        // Assert
        Assert.Equal(ActionEntrypointRejection.MissingPublicConstructor, resolution.Rejection);
    }

    /// <summary>assembly の欠落、Module の外のパス、assembly でないファイルは拒否する。</summary>
    [Theory]
    [InlineData("missing.dll", ActionEntrypointRejection.AssemblyNotFound)]
    [InlineData("../TestActionModule/TestActionModule.dll", ActionEntrypointRejection.AssemblyOutsideModule)]
    [InlineData("module.yaml", ActionEntrypointRejection.AssemblyLoadFailed)]
    public void Resolve_WhenAssemblyIsNotUsable_Rejects(string assembly, ActionEntrypointRejection expected)
    {
        // Act
        var resolution = CreateResolver().Resolve(new DotnetActionEntrypoint(assembly, $"{TestNamespace}.EchoState"));

        // Assert
        Assert.Equal(expected, resolution.Rejection);
    }

    /// <summary>起動口の無い宣言（Builtin 用）は拒否する。</summary>
    [Fact]
    public void Resolve_WhenEntrypointIsMissing_Rejects()
    {
        // Act
        var resolution = CreateResolver().Resolve(null);

        // Assert
        Assert.Equal(ActionEntrypointRejection.UnsupportedRuntime, resolution.Rejection);
    }

    private static ActionEntrypointResolver CreateResolver(string fixture = "TestActionModule") =>
        new(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));

    private static DotnetActionEntrypoint Entrypoint(string typeName) => new(TestAssembly, $"{TestNamespace}.{typeName}");

    private static Task<object?> ExecuteAsync(ActionEntrypointResolution resolution, object? input)
    {
        Assert.True(resolution.IsResolved, resolution.Rejection?.ToString());
        var context = new StateContext { IdempotencyKey = "v1:test", Occurrence = 1, DeliveryCount = 1, Events = null!, Store = null!, ExecutionId = "execution", StateName = "state" };
        return resolution.ExecutorFactory(null!).ExecuteAsync(context, input, CancellationToken.None);
    }
}
