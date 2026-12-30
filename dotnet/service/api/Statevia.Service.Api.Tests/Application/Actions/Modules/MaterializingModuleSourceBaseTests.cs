using Statevia.Infrastructure.Modules;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary><see cref="MaterializingModuleSourceBase"/> の射影とキャッシュの判定の単体テスト。</summary>
public sealed class MaterializingModuleSourceBaseTests
{
    /// <summary>materialize 済み正本を DiscoveredModule DTO へ射影し、SourceLabel を優先して引き継ぐ。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenSourceLabelPresent_ProjectsWithSourceLabel()
    {
        // Arrange
        var sut = new TestMaterializingSource(
            priority: 1,
            sourceType: "oci",
            new MaterializedModule
            {
                ModuleDirectory = "/modules/sample",
                SourceLabel = "oci:registry/sample:1.0.0",
            });

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None);

        // Assert
        var module = Assert.Single(discovered);
        Assert.Equal("sample", module.ModuleDirectoryName);
        Assert.Equal("/modules/sample", module.ModuleDirectory);
        Assert.Equal("oci:registry/sample:1.0.0", module.SourceLabel);
    }

    /// <summary>SourceLabel 未指定時は SourceType を既定ラベルとして用いる。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenSourceLabelMissing_FallsBackToSourceType()
    {
        // Arrange
        var sut = new TestMaterializingSource(
            priority: 1,
            sourceType: "oci",
            new MaterializedModule
            {
                ModuleDirectory = "/modules/sample",
            });

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Equal("oci", Assert.Single(discovered).SourceLabel);
    }

    /// <summary>末尾区切り文字付きの ModuleDirectory からも末尾ディレクトリ名を解決する。</summary>
    [Fact]
    public void ToDiscoveredModule_WhenDirectoryHasTrailingSeparator_ResolvesDirectoryName()
    {
        // Arrange
        var sut = new TestMaterializingSource(priority: 1, sourceType: "oci");
        var materialized = new MaterializedModule
        {
            ModuleDirectory = $"/modules/sample{Path.DirectorySeparatorChar}",
        };

        // Act
        var module = sut.Project(materialized);

        // Assert
        Assert.Equal("sample", module.ModuleDirectoryName);
    }

    /// <summary>null の正本を射影しようとすると ArgumentNullException を投げる。</summary>
    [Fact]
    public void ToDiscoveredModule_WhenNull_Throws()
    {
        // Arrange
        var sut = new TestMaterializingSource(priority: 1, sourceType: "oci");

        // Act / Assert
        Assert.Throws<ArgumentNullException>(() => sut.Project(null!));
    }

    /// <summary>展開の終わったキャッシュは使い回す。</summary>
    [Fact]
    public void FindCachedModuleDirectory_WhenManifestExists_ReturnsModuleDirectory()
    {
        // Arrange
        var cacheDirectory = Directory.CreateTempSubdirectory("statevia-cache-test-").FullName;
        var moduleDirectory = TestModuleFiles.WriteModule(cacheDirectory);

        // Act
        var cached = TestMaterializingSource.FindCached(cacheDirectory);

        // Assert
        Assert.Equal(moduleDirectory, cached);
    }

    /// <summary><c>module.yaml</c> の無いキャッシュは、途中で止まった展開かもしれないので使わない。</summary>
    [Fact]
    public void FindCachedModuleDirectory_WhenManifestMissing_ReturnsNull()
    {
        // Arrange
        var cacheDirectory = Directory.CreateTempSubdirectory("statevia-cache-test-").FullName;
        File.Delete(Path.Combine(TestModuleFiles.WriteModule(cacheDirectory), ModuleManifest.FileName));

        // Act
        var cached = TestMaterializingSource.FindCached(cacheDirectory);

        // Assert
        Assert.Null(cached);
    }

    private sealed class TestMaterializingSource(
        int priority,
        string sourceType,
        params MaterializedModule[] materialized) : MaterializingModuleSourceBase
    {
        public override int Priority { get; } = priority;

        protected override string SourceType { get; } = sourceType;

        public DiscoveredModule Project(MaterializedModule module) => ToDiscoveredModule(module);

        public static string? FindCached(string cacheDirectory) => FindCachedModuleDirectory(cacheDirectory);

        protected override Task<IReadOnlyList<MaterializedModule>> MaterializeModulesAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaterializedModule>>(materialized);
    }
}
