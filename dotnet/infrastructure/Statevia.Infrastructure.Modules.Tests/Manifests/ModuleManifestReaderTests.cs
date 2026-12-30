using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Modules.Manifests;
using System.Text;
using System.Text.Json;

namespace Statevia.Infrastructure.Modules.Tests.Manifests;

/// <summary><see cref="ModuleManifestReader"/> の単体テスト。</summary>
public sealed class ModuleManifestReaderTests : IDisposable
{
    /// <summary>すべての項目を書いた、正しい Manifest。違反のテストは、この一部を置き換えて作る。</summary>
    private const string ValidManifest =
        """
        moduleId: acme.order
        name: Acme Order
        version: "1.0.0"
        execution:
          runtime: dotnet
        actions:
          - actionId: acme.order.create
            execution:
              entrypoint:
                assembly: lib/acme.order.dll
                type: Acme.Order.CreateState
              resources:
                cpu: 0.5
                memoryMiB: 256
                timeoutSeconds: 60
              deliveryPolicy: no-redeliver
            publication:
              displayName: Create order
              description: Creates an order.
              category: Order
              icon: cart
              documentationUrl: https://example.com/docs
              tags: [order, create]
              examples:
                - title: Minimal
                  input: { quantity: 1 }
              inputSchema:
                type: object
                properties:
                  quantity: { type: integer, minimum: 1, default: "1" }
              outputSchema:
                type: object
              ui:
                fieldOrder: [quantity]
                fields:
                  quantity:
                    widget: text
                    labelKey: acme.order.create.ui.fields.quantity.label
                    descriptionKey: acme.order.create.ui.fields.quantity.description
                    placeholderKey: acme.order.create.ui.fields.quantity.placeholder
                    sensitive: true
                enumLabelKeys:
                  small: acme.order.create.ui.enums.small
        """;

    private readonly string _moduleDirectory = Directory.CreateTempSubdirectory("statevia-manifest-test-").FullName;

    /// <inheritdoc />
    public void Dispose() => Directory.Delete(_moduleDirectory, recursive: true);

    /// <summary>正しい Manifest の識別と Execution Contract をそのまま返す。</summary>
    [Fact]
    public void Read_WhenManifestIsValid_ReturnsIdentityAndContract()
    {
        // Act
        var result = ReadManifest(ValidManifest);

        // Assert
        Assert.True(result.IsValid);
        Assert.Empty(result.RejectedActions);
        Assert.Equal(("acme.order", "Acme Order", "1.0.0"), (result.Manifest.ModuleId, result.Manifest.Name, result.Manifest.Version));
        var action = Assert.Single(result.Manifest.Actions);
        Assert.Equal("acme.order.create", action.ActionId);
        Assert.Equal(
            new ActionExecutionContract(
                ActionDeliveryPolicy.NoRedeliver,
                new DotnetActionEntrypoint("lib/acme.order.dll", "Acme.Order.CreateState"),
                new ActionResourceRecommendation(0.5, 256, 60)),
            action.Execution);
    }

    /// <summary>表示名・説明・タグ・入力例を Publication に載せる。</summary>
    [Fact]
    public void Read_WhenManifestIsValid_ReturnsPublicationDescriptor()
    {
        // Act
        var descriptor = ReadSingleAction(ValidManifest).Publication.Descriptor;

        // Assert
        Assert.Equal(("acme.order.create", "1.0.0", "Create order"), (descriptor.ActionId, descriptor.Version, descriptor.DisplayName));
        Assert.Equal(
            ("Creates an order.", "Order", "cart", "https://example.com/docs"),
            (descriptor.Description, descriptor.Category, descriptor.Icon, descriptor.DocumentationUrl));
        Assert.Equal(["order", "create"], descriptor.Tags);
        var example = Assert.Single(descriptor.Examples!);
        Assert.Equal("Minimal", example.Title);
        AssertJson("""{"quantity":1}""", example.Input);
    }

    /// <summary>JSON Schema の値の型は、引用符の有無で決まる。</summary>
    [Fact]
    public void Read_WhenSchemaHasQuotedAndPlainScalars_PreservesTypes()
    {
        // Act
        var schemas = ReadSingleAction(ValidManifest).Publication.SchemaBundle;

        // Assert
        AssertJson(
            """{"type":"object","properties":{"quantity":{"type":"integer","minimum":1,"default":"1"}}}""",
            schemas.InputSchema);
        AssertJson("""{"type":"object"}""", schemas.OutputSchema);
    }

    /// <summary>UI 情報は、機微の指定を含めてすべて残る。</summary>
    [Fact]
    public void Read_WhenUiMetadataIsWritten_KeepsSensitive()
    {
        // Act
        var ui = ReadSingleAction(ValidManifest).Publication.UiMetadata!;

        // Assert
        Assert.Equal(["quantity"], ui.FieldOrder);
        var field = Assert.Single(ui.Fields!);
        Assert.Equal("quantity", field.Key);
        Assert.Equal("text", field.Value.Widget);
        Assert.Equal("acme.order.create.ui.fields.quantity.label", field.Value.LabelKey);
        Assert.Equal("acme.order.create.ui.fields.quantity.description", field.Value.DescriptionKey);
        Assert.Equal("acme.order.create.ui.fields.quantity.placeholder", field.Value.PlaceholderKey);
        Assert.True(field.Value.Sensitive);
        Assert.Equal("acme.order.create.ui.enums.small", ui.EnumLabelKeys!["small"]);
    }

    /// <summary>任意の項目を省くと、宣言なしのまま返す。配送ポリシーだけは標準（再発行する）になる。</summary>
    [Fact]
    public void Read_WhenOptionalValuesAreOmitted_LeavesThemUndeclared()
    {
        // Act
        var action = ReadSingleAction(MinimalManifest());

        // Assert
        Assert.Equal(ActionDeliveryPolicy.Redeliver, action.Execution.DeliveryPolicy);
        Assert.Null(action.Execution.Resources);
        Assert.Null(action.Publication.UiMetadata);
        Assert.Null(action.Publication.Descriptor.Tags);
        Assert.Null(action.Publication.Descriptor.Examples);
    }

    /// <summary>Module 段の execution は既定になり、Action 段に書いた項目だけが項目ごとに勝つ。</summary>
    [Fact]
    public void Read_WhenActionOverridesModuleDefaults_MergesPerField()
    {
        // Arrange
        var manifest = MinimalManifest(
            moduleExecution: """
              runtime: dotnet
              deliveryPolicy: no-redeliver
              resources: { cpu: 1, memoryMiB: 512 }
            """,
            actionExecution: "resources: { memoryMiB: 128 }");

        // Act
        var execution = ReadSingleAction(manifest).Execution;

        // Assert
        Assert.Equal(ActionDeliveryPolicy.NoRedeliver, execution.DeliveryPolicy);
        Assert.Equal(new ActionResourceRecommendation(1, 128), execution.Resources);
    }

    /// <summary>Action 段の配送ポリシーは、Module 段の既定に勝つ。</summary>
    [Fact]
    public void Read_WhenActionDeclaresDeliveryPolicy_OverridesModuleDefault()
    {
        // Arrange
        var manifest = MinimalManifest(
            moduleExecution: """
              runtime: dotnet
              deliveryPolicy: no-redeliver
            """,
            actionExecution: "deliveryPolicy: redeliver");

        // Act
        var execution = ReadSingleAction(manifest).Execution;

        // Assert
        Assert.Equal(ActionDeliveryPolicy.Redeliver, execution.DeliveryPolicy);
    }

    /// <summary>Module の違反があると、Module 全体を拒否し、理由とキーの位置を返す。</summary>
    [Theory]
    [InlineData("name: Acme Order", "name: Acme Order\nowner: acme", ModuleManifestViolationReason.UnknownKey, "owner")]
    [InlineData("runtime: dotnet", "runtime: dotnet\n  entrypoint: {}", ModuleManifestViolationReason.UnknownKey, "execution.entrypoint")]
    [InlineData("memoryMiB: 256", "concurrency: 2", ModuleManifestViolationReason.UnknownKey, "actions[0].execution.resources.concurrency")]
    [InlineData("type: Acme.Order.CreateState", "type: X\n        method: Run", ModuleManifestViolationReason.UnknownKey, "actions[0].execution.entrypoint.method")]
    [InlineData("widget: text", "wigdet: text", ModuleManifestViolationReason.UnknownKey, "actions[0].publication.ui.fields.quantity.wigdet")]
    [InlineData("title: Minimal", "title: Minimal\n          output: {}", ModuleManifestViolationReason.UnknownKey, "actions[0].publication.examples[0].output")]
    [InlineData("name: Acme Order", "name: Acme Order\nname: Other", ModuleManifestViolationReason.DuplicateKey, "line 3")]
    [InlineData("type: integer,", "type: integer, type: string,", ModuleManifestViolationReason.DuplicateKey, "line 30")]
    [InlineData("moduleId: acme.order", "moduleId: ''", ModuleManifestViolationReason.MissingValue, "moduleId")]
    [InlineData("moduleId: acme.order", "moduleId: 'acme.order '", ModuleManifestViolationReason.InvalidValue, "moduleId")]
    [InlineData("name: Acme Order\n", "", ModuleManifestViolationReason.MissingValue, "name")]
    [InlineData("version: \"1.0.0\"", "version: 1.0", ModuleManifestViolationReason.InvalidType, "version")]
    [InlineData("version: \"1.0.0\"", "version: \"1.0\"", ModuleManifestViolationReason.InvalidValue, "version")]
    [InlineData("version: \"1.0.0\"", "version: latest", ModuleManifestViolationReason.InvalidValue, "version")]
    [InlineData("version: \"1.0.0\"", "version: 1.0.0+build", ModuleManifestViolationReason.InvalidValue, "version")]
    [InlineData("moduleId: acme.order", "moduleId: acme/order", ModuleManifestViolationReason.InvalidValue, "moduleId")]
    [InlineData("moduleId: acme.order", "moduleId: ..", ModuleManifestViolationReason.InvalidValue, "moduleId")]
    [InlineData("https://example.com/docs", "javascript:alert(1)", ModuleManifestViolationReason.InvalidValue, "actions[0].publication.documentationUrl")]
    [InlineData("https://example.com/docs", "/docs", ModuleManifestViolationReason.InvalidValue, "actions[0].publication.documentationUrl")]
    [InlineData("name: Acme Order", "name: \"Acme\\nOrder\"", ModuleManifestViolationReason.InvalidValue, "name")]
    [InlineData("cpu: 0.5", "cpu: 0", ModuleManifestViolationReason.InvalidType, "actions[0].execution.resources.cpu")]
    [InlineData("cpu: 0.5", "cpu: .inf", ModuleManifestViolationReason.InvalidType, "actions[0].execution.resources.cpu")]
    [InlineData("cpu: 0.5", "cpu: 1e999", ModuleManifestViolationReason.InvalidType, "actions[0].execution.resources.cpu")]
    [InlineData("memoryMiB: 256", "memoryMiB: 0.5", ModuleManifestViolationReason.InvalidType, "actions[0].execution.resources.memoryMiB")]
    [InlineData("memoryMiB: 256", "memoryMiB: 2147483648", ModuleManifestViolationReason.InvalidType, "actions[0].execution.resources.memoryMiB")]
    [InlineData("timeoutSeconds: 60", "timeoutSeconds: -1", ModuleManifestViolationReason.InvalidType, "actions[0].execution.resources.timeoutSeconds")]
    [InlineData("timeoutSeconds: 60", "timeoutSeconds:", ModuleManifestViolationReason.InvalidType, "actions[0].execution.resources.timeoutSeconds")]
    [InlineData("deliveryPolicy: no-redeliver", "deliveryPolicy: exactly-once", ModuleManifestViolationReason.InvalidValue, "actions[0].execution.deliveryPolicy")]
    [InlineData("deliveryPolicy: no-redeliver", "deliveryPolicy: NoRedeliver", ModuleManifestViolationReason.InvalidValue, "actions[0].execution.deliveryPolicy")]
    [InlineData("assembly: lib/acme.order.dll", "assembly: ../acme.order.dll", ModuleManifestViolationReason.PathOutsideModule, "actions[0].execution.entrypoint.assembly")]
    [InlineData("tags: [order, create]", "tags: [order, 1]", ModuleManifestViolationReason.InvalidType, "actions[0].publication.tags")]
    [InlineData("title: Minimal", "title: ''", ModuleManifestViolationReason.MissingValue, "actions[0].publication.examples[0].title")]
    [InlineData("input: { quantity: 1 }", "input: 1", ModuleManifestViolationReason.InvalidType, "actions[0].publication.examples[0].input")]
    [InlineData("sensitive: true", "sensitive: 'true'", ModuleManifestViolationReason.InvalidType, "actions[0].publication.ui.fields.quantity.sensitive")]
    [InlineData("small: acme", "1: acme", ModuleManifestViolationReason.InvalidType, "actions[0].publication.ui.enumLabelKeys")]
    [InlineData("small: acme.order.create.ui.enums.small", "small: 1", ModuleManifestViolationReason.InvalidType, "actions[0].publication.ui.enumLabelKeys.small")]
    [InlineData("minimum: 1", "minimum: 1e999", ModuleManifestViolationReason.InvalidType, "actions[0].publication.inputSchema.properties.quantity.minimum")]
    [InlineData("displayName: Create order", "displayName: 1", ModuleManifestViolationReason.InvalidType, "actions[0].publication.displayName")]
    public void Read_WhenModuleHasViolation_RejectsModule(
        string original,
        string replacement,
        ModuleManifestViolationReason expectedReason,
        string expectedLocation)
    {
        // Act
        var result = ReadManifest(Replace(original, replacement));

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, violation => (violation.Reason, violation.Location) == (expectedReason, expectedLocation));
    }

    /// <summary>Builtin の名前空間の moduleId は、Module ごと拒否する。</summary>
    [Theory]
    [InlineData("statevia.action.builtin")]
    [InlineData("statevia.action.builtin.extra")]
    [InlineData("Statevia.Action.Builtin")]
    public void Read_WhenModuleIdIsBuiltinNamespace_RejectsModule(string moduleId)
    {
        // Act
        var result = ReadManifest(Replace("moduleId: acme.order", $"moduleId: {moduleId}"));

        // Assert
        Assert.Contains(
            result.Violations,
            violation => (violation.Reason, violation.Location) == (ModuleManifestViolationReason.ReservedNamespace, "moduleId"));
    }

    /// <summary>短い moduleId の下に置いても、Builtin の名前空間の actionId は登録しない。</summary>
    [Fact]
    public void Read_WhenActionIdIsBuiltinNamespace_RejectsAction()
    {
        // Arrange
        var manifest = Replace("moduleId: acme.order", "moduleId: statevia.action")
            .Replace("actionId: acme.order.create", "actionId: statevia.action.builtin.execution.noop", StringComparison.Ordinal);

        // Act
        var result = ReadManifest(manifest);

        // Assert
        Assert.Contains(
            result.RejectedActions.SelectMany(action => action.Violations),
            violation => violation.Reason == ModuleManifestViolationReason.ReservedNamespace);
    }

    /// <summary>1 つの Action の中で閉じる違反は、その Action だけを拒否し、actionId と理由を返す。</summary>
    [Theory]
    [InlineData("actionId: acme.order.create", "actionId: acme.other.create", ModuleManifestViolationReason.NamespaceMismatch, "actions[0].actionId")]
    [InlineData("actionId: acme.order.create", "actionId: acme.order.", ModuleManifestViolationReason.InvalidValue, "actions[0].actionId")]
    [InlineData("actionId: acme.order.create", "actionId: ''", ModuleManifestViolationReason.MissingValue, "actions[0].actionId")]
    [InlineData("runtime: dotnet", "runtime: python", ModuleManifestViolationReason.UnsupportedRuntime, "actions[0].execution.runtime")]
    [InlineData("  runtime: dotnet", "  deliveryPolicy: redeliver", ModuleManifestViolationReason.MissingValue, "actions[0].execution.runtime")]
    [InlineData("assembly: lib/acme.order.dll\n", "", ModuleManifestViolationReason.MissingValue, "actions[0].execution.entrypoint.assembly")]
    [InlineData("type: Acme.Order.CreateState", "type: ''", ModuleManifestViolationReason.MissingValue, "actions[0].execution.entrypoint.type")]
    [InlineData("type: Acme.Order.CreateState", "type: 'Acme.State`1[[System.String]]'", ModuleManifestViolationReason.InvalidValue, "actions[0].execution.entrypoint.type")]
    [InlineData("displayName: Create order", "displayName: ' '", ModuleManifestViolationReason.MissingValue, "actions[0].publication.displayName")]
    [InlineData("quantity.label", "quantity.title", ModuleManifestViolationReason.InvalidUiMetadata, "actions[0].publication.ui")]
    public void Read_WhenActionHasViolation_RejectsOnlyThatAction(
        string original,
        string replacement,
        ModuleManifestViolationReason expectedReason,
        string expectedLocation)
    {
        // Act
        var result = ReadManifest(Replace(original, replacement));

        // Assert
        Assert.True(result.IsValid);
        Assert.Empty(result.Manifest.Actions);
        var rejected = Assert.Single(result.RejectedActions);
        Assert.Contains(rejected.Violations, violation => (violation.Reason, violation.Location) == (expectedReason, expectedLocation));
    }

    /// <summary>起動口・Publication・schema の無い Action は登録しない。</summary>
    [Theory]
    [InlineData("execution", "actions[0].execution.entrypoint")]
    [InlineData("publication", "actions[0].publication")]
    [InlineData("inputSchema", "actions[0].publication.inputSchema")]
    [InlineData("outputSchema", "actions[0].publication.outputSchema")]
    public void Read_WhenRequiredSectionIsMissing_RejectsAction(string omitted, string expectedLocation)
    {
        // Arrange
        var execution = "\n    execution: { entrypoint: { assembly: a.dll, type: A } }";
        string[] schemas = ["inputSchema", "outputSchema"];
        var schemaText = string.Concat(schemas.Where(key => key != omitted).Select(key => $", {key}: {{ type: object }}"));
        var publication = $"\n    publication: {{ displayName: A{schemaText} }}";
        var manifest =
            $"""
            moduleId: acme
            name: Acme
            version: "1.0.0"
            execution: {"{"} runtime: dotnet {"}"}
            actions:
              - actionId: acme.a{(omitted == "execution" ? "" : execution)}{(omitted == "publication" ? "" : publication)}
            """;

        // Act
        var result = ReadManifest(manifest);

        // Assert
        var rejected = Assert.Single(result.RejectedActions);
        Assert.Equal("acme.a", rejected.ActionId);
        var violation = Assert.Single(rejected.Violations);
        Assert.Equal((ModuleManifestViolationReason.MissingValue, expectedLocation), (violation.Reason, violation.Location));
    }

    /// <summary>違反のある Action があっても、残りの Action は登録できる。</summary>
    [Fact]
    public void Read_WhenOneOfActionsHasViolation_KeepsOthers()
    {
        // Act
        var result = ModuleManifestReader.Read(FixtureDirectory("MalformedActionModule"));

        // Assert
        Assert.True(result.IsValid);
        Assert.Equal("malformed.module.good", Assert.Single(result.Manifest.Actions).ActionId);
        Assert.Equal(
            [null, "wrong.prefix.action", "malformed.module.noentrypoint"],
            result.RejectedActions.Select(action => action.ActionId));
    }

    /// <summary>runtime の違反で Action を拒否するときも、起動口の型の違いは Module の違反として報告する。</summary>
    [Fact]
    public void Read_WhenRuntimeAndEntrypointTypeAreBothInvalid_RejectsModule()
    {
        // Arrange
        var manifest = Replace("runtime: dotnet", "runtime: python")
            .Replace("type: Acme.Order.CreateState", "type: 1", StringComparison.Ordinal);

        // Act
        var result = ReadManifest(manifest);

        // Assert
        var violation = Assert.Single(result.Violations);
        Assert.Equal(
            (ModuleManifestViolationReason.InvalidType, "actions[0].execution.entrypoint.type"),
            (violation.Reason, violation.Location));
    }

    /// <summary>型の違う必須の値には、「値が無い」という違反を重ねない。</summary>
    [Fact]
    public void Read_WhenRequiredValueHasWrongType_ReportsOnlyTypeViolation()
    {
        // Act
        var result = ReadManifest(Replace("moduleId: acme.order", "moduleId: 1"));

        // Assert
        Assert.Equal(ModuleManifestViolationReason.InvalidType, Assert.Single(result.Violations).Reason);
    }

    /// <summary>形式に合わない actionId は、結果に値を残さない。</summary>
    [Fact]
    public void Read_WhenActionIdHasControlCharacter_DoesNotExposeValue()
    {
        // Act
        var result = ReadManifest(Replace("actionId: acme.order.create", "actionId: \"acme.order.a\\nforged\""));

        // Assert
        var rejected = Assert.Single(result.RejectedActions);
        Assert.Null(rejected.ActionId);
        Assert.Contains(rejected.Violations, violation => violation.Reason == ModuleManifestViolationReason.InvalidValue);
    }

    /// <summary>テスト用 Module の Manifest は、すべての Action を読み取れる。</summary>
    [Theory]
    [InlineData("TestActionModule", "test.module.echo")]
    [InlineData("PrivateCtorActionModule", "private.ctor.action")]
    public void Read_WhenFixtureManifestIsValid_ReturnsAction(string fixture, string expectedActionId)
    {
        // Act
        var result = ModuleManifestReader.Read(FixtureDirectory(fixture));

        // Assert
        Assert.True(result.IsValid, string.Join('\n', result.Violations));
        Assert.Empty(result.RejectedActions);
        Assert.Equal(expectedActionId, Assert.Single(result.Manifest.Actions).ActionId);
    }

    /// <summary>同じ actionId が 2 回あると、どちらが正しいか決められないので Module を拒否する。</summary>
    [Fact]
    public void Read_WhenActionIdIsDuplicated_RejectsModule()
    {
        // Arrange
        var manifest = MinimalManifest();
        var action = manifest[manifest.IndexOf("  - actionId", StringComparison.Ordinal)..];

        // Act
        var result = ReadManifest($"{manifest}\n{action}");

        // Assert
        Assert.False(result.IsValid);
        var violation = Assert.Single(result.Violations);
        Assert.Equal(
            (ModuleManifestViolationReason.DuplicateActionId, "actions[1].actionId"),
            (violation.Reason, violation.Location));
    }

    /// <summary>Action が 1 つも無い Module は拒否する。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("actions: []")]
    public void Read_WhenActionsAreEmpty_RejectsModule(string actions)
    {
        // Act
        var result = ReadManifest($"moduleId: acme\nname: Acme\nversion: \"1.0.0\"\n{actions}");

        // Assert
        var violation = Assert.Single(result.Violations);
        Assert.Equal((ModuleManifestViolationReason.MissingValue, "actions"), (violation.Reason, violation.Location));
    }

    /// <summary>Action の数は 256 件まで受け付け、超えると Module を拒否する。</summary>
    [Theory]
    [InlineData(256, true)]
    [InlineData(257, false)]
    public void Read_ChecksActionCountLimit(int actionCount, bool expectedValid)
    {
        // Arrange
        var actions = string.Join(", ", Enumerable.Repeat("{}", actionCount));

        // Act
        var result = ReadManifest($"moduleId: acme\nname: Acme\nversion: \"1.0.0\"\nactions: [{actions}]");

        // Assert
        Assert.Equal(expectedValid, result.IsValid);
        Assert.Equal(
            expectedValid ? [] : [(ModuleManifestViolationReason.InvalidValue, "actions")],
            result.Violations.Select(violation => (violation.Reason, violation.Location)));
    }

    /// <summary>深い位置に大量の違反があっても、上限で打ち切る。</summary>
    [Fact]
    public void Read_WhenManyDeepViolations_StopsAtLimit()
    {
        // Arrange
        var key = new string('k', 64);
        var prefix = string.Concat(Enumerable.Range(0, 45).Select(_ => $"{{{key}: "));
        var values = string.Join(",", Enumerable.Repeat("1e999", 100_000));

        // Act
        var result = ReadManifest($"{prefix}[{values}]{new string('}', 45)}");

        // Assert
        Assert.Equal(20, result.Violations.Count);
        Assert.All(result.Violations, violation => Assert.Equal(ModuleManifestViolationReason.InvalidType, violation.Reason));
    }

    /// <summary>YAML として読めない本文と、読むと内容が落ちる本文は拒否する。</summary>
    [Theory]
    [InlineData("moduleId: [")]
    [InlineData("a: &x 1\nb: *x")]
    [InlineData("moduleId: NaN")]
    [InlineData("moduleId: acme\n---\nmoduleId: other")]
    public void Read_WhenYamlIsNotAcceptable_RejectsModule(string content)
    {
        // Act
        var result = ReadManifest(content);

        // Assert
        Assert.False(result.IsValid);
        Assert.Equal(ModuleManifestViolationReason.InvalidYaml, Assert.Single(result.Violations).Reason);
    }

    /// <summary>50 段を超えるネストは拒否する。</summary>
    [Fact]
    public void Read_WhenNestedTooDeeply_RejectsModule()
    {
        // Arrange
        var content = $"a: {new string('[', 50)}{new string(']', 50)}";

        // Act
        var result = ReadManifest(content);

        // Assert
        Assert.Equal(ModuleManifestViolationReason.InvalidYaml, Assert.Single(result.Violations).Reason);
    }

    /// <summary>ルートがマップでない本文と空のファイルは拒否する。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("- a")]
    [InlineData("text")]
    public void Read_WhenRootIsNotMapping_RejectsModule(string content)
    {
        // Act
        var result = ReadManifest(content);

        // Assert
        Assert.Equal(ModuleManifestViolationReason.InvalidType, Assert.Single(result.Violations).Reason);
    }

    /// <summary>大きさの上限ちょうどは受け付け、1 バイトでも超えると拒否する。</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void Read_ChecksFileSizeLimit(int excessBytes, bool expectedValid)
    {
        // Arrange
        var manifest = $"{MinimalManifest()}\n#";
        var padding = new string('x', ModuleManifestReader.MaxFileSizeBytes - Encoding.UTF8.GetByteCount(manifest) + excessBytes);

        // Act
        var result = ReadManifest(manifest + padding);

        // Assert
        Assert.Equal(expectedValid, result.IsValid);
        Assert.Equal(
            expectedValid ? [] : [ModuleManifestViolationReason.TooLarge],
            result.Violations.Select(violation => violation.Reason));
    }

    /// <summary>UTF-8 でないファイルは、文字を置き換えて読まずに拒否する。</summary>
    [Fact]
    public void Read_WhenEncodingIsNotUtf8_RejectsModule()
    {
        // Arrange
        File.WriteAllBytes(ManifestPath, [.. "name: "u8, 0xFF, 0xFE]);

        // Act
        var result = ModuleManifestReader.Read(_moduleDirectory);

        // Assert
        Assert.Equal(ModuleManifestViolationReason.InvalidYaml, Assert.Single(result.Violations).Reason);
    }

    /// <summary>BOM の付いた UTF-8 は受け付ける。</summary>
    [Fact]
    public void Read_WhenFileHasBom_ReturnsManifest()
    {
        // Arrange
        File.WriteAllText(ManifestPath, MinimalManifest(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        // Act
        var result = ModuleManifestReader.Read(_moduleDirectory);

        // Assert
        Assert.True(result.IsValid);
    }

    /// <summary><c>module.yaml</c> が無いことを、理由として返す。</summary>
    [Fact]
    public void Read_WhenManifestIsMissing_ReportsManifestMissing()
    {
        // Act
        var result = ModuleManifestReader.Read(_moduleDirectory);

        // Assert
        Assert.Equal(ModuleManifestViolationReason.ManifestMissing, Assert.Single(result.Violations).Reason);
    }

    /// <summary>違反には、書かれた値を入れない。長いキーと改行を含むキーは、ログに出せる形にする。</summary>
    [Fact]
    public void Read_WhenUnknownKeyHoldsSecret_DoesNotExposeValue()
    {
        // Arrange
        var longKey = new string('k', 200);

        // Act
        var result = ReadManifest($"\"api\\nKey\": s3cret\n{longKey}: s3cret");

        // Assert
        Assert.DoesNotContain(result.Violations, violation => violation.ToString().Contains("s3cret", StringComparison.Ordinal));
        Assert.Contains(result.Violations, violation => violation.Location == "api?Key");
        Assert.Contains(result.Violations, violation => violation.Location == new string('k', 64));
    }

    /// <summary>違反が多くても、返す数を上限で止める。</summary>
    [Fact]
    public void Read_WhenManyViolations_LimitsReportedCount()
    {
        // Arrange
        var content = string.Join('\n', Enumerable.Range(0, 100).Select(index => $"unknown{index}: 1"));

        // Act
        var result = ReadManifest(content);

        // Assert
        Assert.Equal(20, result.Violations.Count);
    }

    private string ManifestPath => Path.Combine(_moduleDirectory, "module.yaml");

    private static string FixtureDirectory(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static string Replace(string original, string replacement)
    {
        var manifest = ValidManifest.ReplaceLineEndings("\n");
        Assert.Contains(original, manifest, StringComparison.Ordinal);
        return manifest.Replace(original, replacement, StringComparison.Ordinal);
    }

    private static string MinimalManifest(string moduleExecution = "  runtime: dotnet", string actionExecution = "") =>
        $$"""
        moduleId: acme
        name: Acme
        version: "1.0.0"
        execution:
        {{moduleExecution}}
        actions:
          - actionId: acme.a
            execution:
              entrypoint: { assembly: a.dll, type: A }
              {{actionExecution}}
            publication:
              displayName: A
              inputSchema: { type: object }
              outputSchema: { type: object }
        """;

    private static void AssertJson(string expected, JsonDocument actual)
    {
        using var expectedDocument = JsonDocument.Parse(expected);
        Assert.True(JsonElement.DeepEquals(expectedDocument.RootElement, actual.RootElement), actual.RootElement.GetRawText());
    }

    private Statevia.Core.Actions.Abstractions.Modules.ModuleManifestAction ReadSingleAction(string manifest)
    {
        var result = ReadManifest(manifest);
        Assert.True(result.IsValid, string.Join('\n', result.Violations));
        return Assert.Single(result.Manifest.Actions);
    }

    private ModuleManifestReadResult ReadManifest(string content)
    {
        File.WriteAllText(ManifestPath, content);
        return ModuleManifestReader.Read(_moduleDirectory);
    }
}
