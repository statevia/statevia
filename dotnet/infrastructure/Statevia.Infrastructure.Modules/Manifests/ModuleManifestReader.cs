using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Engine.Abstractions;
using System.Text;

namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>Module ディレクトリの <c>module.yaml</c>（Manifest）を読み、公開契約として検証する。</summary>
/// <remarks>
/// <para>
/// assembly を load しなくても分かることだけを確かめる。起動口の型は <see cref="ActionEntrypointResolver"/> が確かめる。
/// Service API・Action Host・CLI が同じ実装を使う。
/// </para>
/// <para>
/// スキーマは閉じている。知らないキー、重複したキー、値の型の違いは Module の違反で、Module 全体をロードしない。
/// 1 つの Action の中で閉じる違反（actionId の名前空間、runtime、起動口、Publication の不足）は、その Action だけを登録しない。
/// </para>
/// <para>違反は例外ではなく結果で返す。結果には Manifest に書かれた値を入れない。</para>
/// </remarks>
public static class ModuleManifestReader
{
    /// <summary><c>module.yaml</c> の大きさの上限（1 MiB）。</summary>
    /// <remarks>first-party の Manifest は数 KB で足りる。大きなファイルを解析してメモリを使い切らないように、読む前に止める。</remarks>
    public const int MaxFileSizeBytes = 1024 * 1024;

    /// <summary>1 つの Module に書ける Action の数の上限。中身の無い Action を大量に並べたファイルで、メモリとログが膨らむのを防ぐ。</summary>
    private const int MaxActionCount = 256;

    private const string IdentifierRule = "Use up to 256 letters, digits, '.', '_' or '-'. Segments between '.' must not be empty.";
    private const string DisplayTextRule = "Use up to 256 characters without control characters.";
    private const string VersionRule = "Use 'major.minor.patch' with an optional '-prerelease'. Build metadata is not allowed.";
    private const string TypeNameRule = "Use a namespace-qualified type name without type arguments (up to 512 characters).";

    // 複数の箇所で使うキーの名前。
    private const string ExecutionKey = "execution";
    private const string RuntimeKey = "runtime";
    private const string ActionIdKey = "actionId";
    private const string AssemblyKey = "assembly";
    private const string ActionsKey = "actions";
    private const string DeliveryPolicyKey = "deliveryPolicy";

    private static readonly string[] RootKeys = ["moduleId", "name", "version", ExecutionKey, ActionsKey];
    private static readonly string[] ModuleExecutionKeys = [RuntimeKey, "resources", DeliveryPolicyKey];
    private static readonly string[] ActionKeys = [ActionIdKey, ExecutionKey, "publication"];
    private static readonly string[] ActionExecutionKeys = [RuntimeKey, "entrypoint", "resources", DeliveryPolicyKey];
    private static readonly string[] EntrypointKeys = [AssemblyKey, "type"];
    private static readonly string[] ResourceKeys = ["cpu", "memoryMiB", "timeoutSeconds"];

    /// <summary>UTF-8 のファイルの先頭に付くことのある BOM。YAML の本文には含めない。</summary>
    private const char ByteOrderMark = '\uFEFF';

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Module ディレクトリの Manifest を読む。</summary>
    /// <param name="moduleDirectory">Module ディレクトリのパス。</param>
    /// <returns>Manifest と登録しない Action、または Module の違反。</returns>
    public static ModuleManifestReadResult Read(string moduleDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleDirectory);

        try
        {
            return ReadContent(Path.Combine(moduleDirectory, ModuleManifest.FileName));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return RejectFile(ModuleManifestViolationReason.ManifestMissing, "module.yaml was not found in the module directory.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RejectFile(ModuleManifestViolationReason.Unreadable, $"module.yaml could not be read ({ex.GetType().Name}).");
        }
    }

    private static ModuleManifestReadResult ReadContent(string manifestPath)
    {
        using var stream = File.OpenRead(manifestPath);

        // 読んでいる間にファイルが伸びても途中で切れた本文を読まないように、長さではなく読めた量で確かめる。
        var buffer = new byte[MaxFileSizeBytes + 1];
        var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (length > MaxFileSizeBytes)
        {
            return RejectFile(ModuleManifestViolationReason.TooLarge, $"module.yaml must not exceed {MaxFileSizeBytes} bytes.");
        }

        try
        {
            return Parse(StrictUtf8.GetString(buffer, 0, length).TrimStart(ByteOrderMark));
        }
        catch (DecoderFallbackException)
        {
            return RejectFile(ModuleManifestViolationReason.InvalidYaml, "module.yaml must be encoded in UTF-8.");
        }
    }

    private static ModuleManifestReadResult RejectFile(ModuleManifestViolationReason reason, string detail) =>
        ModuleManifestReadResult.Rejected(new ModuleManifestViolation(reason, string.Empty, detail));

    private static ModuleManifestReadResult Parse(string content)
    {
        var violations = new ManifestViolationCollection();
        var root = ManifestYamlParser.Parse(content, violations);
        if (violations.Count > 0)
        {
            return Reject(violations);
        }

        return ManifestMap.Create(root, string.Empty, violations, RootKeys) is { } map
            ? ReadModule(map, violations)
            : Reject(violations);
    }

    private static ModuleManifestReadResult Reject(ManifestViolationCollection violations) =>
        ModuleManifestReadResult.Rejected(violations);

    private static ModuleManifestReadResult ReadModule(ManifestMap root, ManifestViolationCollection violations)
    {
        var moduleId = ReadRequiredText(root, "moduleId", ManifestTextRules.IsIdentifier, IdentifierRule, violations);
        ReportBuiltinNamespace(moduleId, root.LocationOf("moduleId"), violations);
        var name = ReadRequiredText(root, "name", ManifestTextRules.IsDisplayText, DisplayTextRule, violations);
        var version = ReadRequiredText(root, "version", ManifestTextRules.IsVersion, VersionRule, violations);
        var defaults = root.GetMap(ExecutionKey, ModuleExecutionKeys) is { } execution
            ? ReadExecution(execution, violations)
            : ExecutionValues.Empty;
        var actions = ReadActionMaps(root, violations)
            .Select(action => ReadAction(action, moduleId, version, defaults, violations))
            .ToList();

        ReportDuplicateActionIds(actions, violations);

        if (moduleId is null || name is null || version is null || violations.Count > 0)
        {
            return Reject(violations);
        }

        return ModuleManifestReadResult.Accepted(
            new ModuleManifest(moduleId, name, version, actions.Select(action => action.Action).OfType<ModuleManifestAction>().ToList()),
            actions.Where(action => action.Action is null)
                .Select(action => new RejectedManifestAction(action.ActionId, action.Violations))
                .ToList());
    }

    private static List<ManifestMap> ReadActionMaps(ManifestMap root, ManifestViolationCollection violations)
    {
        var violationCount = violations.Count;
        var items = root.GetList(ActionsKey) ?? [];
        if (items.Count == 0 && violations.Count == violationCount)
        {
            violations.Add(new(
                ModuleManifestViolationReason.MissingValue,
                ActionsKey,
                "At least one action is required."));
        }

        if (items.Count > MaxActionCount)
        {
            violations.Add(new(
                ModuleManifestViolationReason.InvalidValue,
                ActionsKey,
                $"A module can declare up to {MaxActionCount} actions."));
            return [];
        }

        return items
            .Select((item, index) => ManifestMap.Create(item, $"{ActionsKey}[{index}]", violations, ActionKeys))
            .OfType<ManifestMap>()
            .ToList();
    }

    private static void ReportDuplicateActionIds(
        IEnumerable<ActionReadResult> actions,
        ManifestViolationCollection violations)
    {
        var duplicates = actions
            .Where(action => action.ActionId is not null)
            .GroupBy(action => action.ActionId, StringComparer.Ordinal)
            .SelectMany(group => group.Skip(1));
        foreach (var action in duplicates)
        {
            violations.Add(new(
                ModuleManifestViolationReason.DuplicateActionId,
                ManifestLocation.Append(action.Location, ActionIdKey),
                "The same actionId appears more than once."));
        }
    }

    private static ActionReadResult ReadAction(
        ManifestMap action,
        string? moduleId,
        string? version,
        ExecutionValues defaults,
        ManifestViolationCollection moduleViolations)
    {
        var actionViolations = new ManifestViolationCollection();
        var actionId = ReadRequiredText(action, ActionIdKey, ManifestTextRules.IsIdentifier, IdentifierRule, actionViolations);
        if (actionId is not null && moduleId is not null && !IsInModuleNamespace(actionId, moduleId))
        {
            actionViolations.Add(new(
                ModuleManifestViolationReason.NamespaceMismatch,
                action.LocationOf(ActionIdKey),
                "actionId must have the form '{moduleId}.{actionName}'."));
        }

        ReportBuiltinNamespace(actionId, action.LocationOf(ActionIdKey), actionViolations);
        var contract = ReadContract(action, defaults, moduleViolations, actionViolations);
        var publication = ManifestPublicationReader.Read(action, actionId, version, moduleViolations, actionViolations);

        return new ActionReadResult(
            action.Location,
            actionId,
            actionViolations.Count == 0 && actionId is not null && contract is not null && publication is not null
                ? new ModuleManifestAction(actionId, contract, publication)
                : null,
            actionViolations);
    }

    private static void ReportBuiltinNamespace(string? id, string location, ManifestViolationCollection violations)
    {
        if (id is not null && ManifestTextRules.IsBuiltinNamespace(id))
        {
            violations.Add(new(
                ModuleManifestViolationReason.ReservedNamespace,
                location,
                "The 'statevia.action.builtin' namespace is reserved for builtin actions."));
        }
    }

    private static bool IsInModuleNamespace(string actionId, string moduleId) =>
        actionId.StartsWith($"{moduleId}.", StringComparison.Ordinal) && actionId.Length > moduleId.Length + 1;

    private static ActionExecutionContract? ReadContract(
        ManifestMap action,
        ExecutionValues defaults,
        ManifestViolationCollection moduleViolations,
        ManifestViolationCollection actionViolations)
    {
        var execution = action.GetMap(ExecutionKey, ActionExecutionKeys);
        var values = execution is null ? defaults : ReadExecution(execution, moduleViolations).WithDefaults(defaults);
        var entrypointMap = execution?.GetMap("entrypoint", EntrypointKeys);

        // 型の違いとパスの違反は Module の違反なので、Action の違反で抜ける前に読む。
        var assembly = entrypointMap is null ? null : ReadAssemblyPath(entrypointMap, moduleViolations);
        var type = entrypointMap is null
            ? null
            : ReadRequiredText(entrypointMap, "type", ManifestTextRules.IsTypeName, TypeNameRule, actionViolations);

        var executionLocation = action.LocationOf(ExecutionKey);
        if (!IsSupportedRuntime(values.Runtime, ManifestLocation.Append(executionLocation, RuntimeKey), actionViolations))
        {
            return null;
        }

        if (entrypointMap is null)
        {
            actionViolations.Add(new(
                ModuleManifestViolationReason.MissingValue,
                ManifestLocation.Append(executionLocation, "entrypoint"),
                "An entrypoint is required for every action."));
            return null;
        }

        if (string.IsNullOrWhiteSpace(assembly))
        {
            entrypointMap.ReportMissing(AssemblyKey, actionViolations);
        }

        return string.IsNullOrWhiteSpace(assembly) || type is null
            ? null
            : new ActionExecutionContract(
                values.DeliveryPolicy ?? ActionDeliveryPolicy.Redeliver,
                new DotnetActionEntrypoint(assembly, type),
                values.Resources);
    }

    private static bool IsSupportedRuntime(string? runtime, string location, ManifestViolationCollection actionViolations)
    {
        switch (runtime)
        {
            case DotnetActionEntrypoint.RuntimeName:
                return true;
            case null:
                actionViolations.Add(new(
                    ModuleManifestViolationReason.MissingValue,
                    location,
                    "runtime is required on the action or in the module-level execution."));
                return false;
            default:
                actionViolations.Add(new(
                    ModuleManifestViolationReason.UnsupportedRuntime,
                    location,
                    $"Supported runtimes: {DotnetActionEntrypoint.RuntimeName}."));
                return false;
        }
    }

    private static string? ReadAssemblyPath(ManifestMap entrypoint, ManifestViolationCollection moduleViolations)
    {
        var assembly = entrypoint.GetString(AssemblyKey);
        if (!string.IsNullOrWhiteSpace(assembly) && !ModuleRelativePath.IsValid(assembly))
        {
            moduleViolations.Add(new(
                ModuleManifestViolationReason.PathOutsideModule,
                entrypoint.LocationOf(AssemblyKey),
                "assembly must be a relative path inside the module directory, separated by '/'."));
        }

        return assembly;
    }

    private static ExecutionValues ReadExecution(ManifestMap execution, ManifestViolationCollection moduleViolations) =>
        new(
            execution.GetString(RuntimeKey),
            execution.GetMap("resources", ResourceKeys) is { } resources
                ? new ActionResourceRecommendation(
                    resources.GetPositiveNumber("cpu"),
                    resources.GetPositiveInteger("memoryMiB"),
                    resources.GetPositiveInteger("timeoutSeconds"))
                : null,
            ReadDeliveryPolicy(execution, moduleViolations));

    private static ActionDeliveryPolicy? ReadDeliveryPolicy(
        ManifestMap execution,
        ManifestViolationCollection moduleViolations)
    {
        switch (execution.GetString(DeliveryPolicyKey))
        {
            case null:
                return null;
            case "redeliver":
                return ActionDeliveryPolicy.Redeliver;
            case "no-redeliver":
                return ActionDeliveryPolicy.NoRedeliver;
            default:
                moduleViolations.Add(new(
                    ModuleManifestViolationReason.InvalidValue,
                    execution.LocationOf(DeliveryPolicyKey),
                    "Expected 'redeliver' or 'no-redeliver'."));
                return null;
        }
    }

    /// <summary>必須の文字列を読む。形式に合わない値は結果にもログにも残さないように、違反を足して捨てる。</summary>
    private static string? ReadRequiredText(
        ManifestMap map,
        string key,
        Func<string, bool> isValid,
        string rule,
        ManifestViolationCollection violations)
    {
        var value = map.GetString(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            map.ReportMissing(key, violations);
            return null;
        }

        if (isValid(value))
        {
            return value;
        }

        violations.Add(new(ModuleManifestViolationReason.InvalidValue, map.LocationOf(key), rule));
        return null;
    }

    /// <summary>1 つの Action を読んだ結果。違反があれば <paramref name="Action"/> は <see langword="null"/>。</summary>
    private sealed record ActionReadResult(
        string Location,
        string? ActionId,
        ModuleManifestAction? Action,
        IReadOnlyList<ModuleManifestViolation> Violations);

    /// <summary>Module 段と Action 段のどちらにも書ける <c>execution</c> の値。書かれていない項目は <see langword="null"/>。</summary>
    private sealed record ExecutionValues(
        string? Runtime,
        ActionResourceRecommendation? Resources,
        ActionDeliveryPolicy? DeliveryPolicy)
    {
        /// <summary>何も書かれていない値。</summary>
        public static ExecutionValues Empty { get; } = new(null, null, null);

        /// <summary>書かれていない項目を、項目ごとに既定で埋める。</summary>
        public ExecutionValues WithDefaults(ExecutionValues defaults) =>
            new(
                Runtime ?? defaults.Runtime,
                Resources is null || defaults.Resources is null
                    ? Resources ?? defaults.Resources
                    : new ActionResourceRecommendation(
                        Resources.Cpu ?? defaults.Resources.Cpu,
                        Resources.MemoryMiB ?? defaults.Resources.MemoryMiB,
                        Resources.TimeoutSeconds ?? defaults.Resources.TimeoutSeconds),
                DeliveryPolicy ?? defaults.DeliveryPolicy);
    }
}
