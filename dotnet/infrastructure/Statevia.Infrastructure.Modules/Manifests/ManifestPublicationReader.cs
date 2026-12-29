using Statevia.Core.Actions.Abstractions.Publication;
using Statevia.Infrastructure.Modules.Publication;
using System.Text.Json;
using PublicationDescriptor = Statevia.Core.Actions.Abstractions.Publication.ActionDescriptor;

namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>Manifest の <c>publication</c> から <see cref="ActionPublication"/> を組み立てる。</summary>
/// <remarks>
/// 表示名か入出力の schema の無い Action は登録しない。登録しても、定義の検証で使えないため。
/// JSON Schema と入力例の中身は作者が決めるので、キーを確かめずにそのまま JSON にする。
/// </remarks>
internal static class ManifestPublicationReader
{
    private static readonly string[] PublicationKeys =
    [
        "displayName", "description", "category", "icon", "documentationUrl", "tags", "examples",
        "inputSchema", "outputSchema", "ui",
    ];

    private static readonly string[] ExampleKeys = ["title", "input"];
    private static readonly string[] UiKeys = ["fieldOrder", "fields", "enumLabelKeys"];

    private static readonly string[] FieldHintKeys =
        ["widget", "labelKey", "descriptionKey", "placeholderKey", "sensitive"];

    /// <summary>1 つの Action の Publication を読む。</summary>
    /// <param name="action">Action のマップ。</param>
    /// <param name="actionId">actionId。無ければ <see langword="null"/>。</param>
    /// <param name="version">Module の版。無ければ <see langword="null"/>。</param>
    /// <param name="moduleViolations">Module の違反の追加先。</param>
    /// <param name="actionViolations">Action の違反の追加先。</param>
    /// <returns>Publication。違反があって組み立てられなければ <see langword="null"/>。</returns>
    public static ActionPublication? Read(
        ManifestMap action,
        string? actionId,
        string? version,
        ICollection<ModuleManifestViolation> moduleViolations,
        ICollection<ModuleManifestViolation> actionViolations)
    {
        const string publicationKey = "publication";
        if (action.GetMap(publicationKey, PublicationKeys) is not { } map)
        {
            action.ReportMissing(publicationKey, actionViolations);
            return null;
        }

        var displayName = map.GetString("displayName");
        if (string.IsNullOrWhiteSpace(displayName))
        {
            map.ReportMissing("displayName", actionViolations);
        }

        var inputSchema = ReadSchema(map, "inputSchema", actionViolations);
        var outputSchema = ReadSchema(map, "outputSchema", actionViolations);
        var examples = ReadExamples(map, moduleViolations);
        var uiMetadata = ReadUiMetadata(map, moduleViolations);
        var description = map.GetString("description");
        var category = map.GetString("category");
        var icon = map.GetString("icon");
        var documentationUrl = map.GetString("documentationUrl");
        if (documentationUrl is not null && !ManifestTextRules.IsDocumentationUrl(documentationUrl))
        {
            moduleViolations.Add(new(
                ModuleManifestViolationReason.InvalidValue,
                map.LocationOf("documentationUrl"),
                "Use an absolute http or https URL."));
        }

        var tags = map.GetStringList("tags");

        if (actionId is null || version is null || string.IsNullOrWhiteSpace(displayName)
            || inputSchema is null || outputSchema is null)
        {
            return null;
        }

        var publication = new ActionPublication(
            new PublicationDescriptor(
                actionId,
                version,
                displayName,
                description,
                category,
                icon,
                documentationUrl,
                tags,
                examples),
            new ActionSchemaBundle(inputSchema, outputSchema),
            uiMetadata);

        return HasValidUiKeys(actionId, publication, map, actionViolations) ? publication : null;
    }

    private static bool HasValidUiKeys(
        string actionId,
        ActionPublication publication,
        ManifestMap map,
        ICollection<ModuleManifestViolation> actionViolations)
    {
        try
        {
            ActionUiMetadataValidator.Validate(actionId, publication);
            return true;
        }
        catch (ArgumentException)
        {
            // 例外の本文には Manifest の値（i18n キー）が入るので、規則だけを残す。
            actionViolations.Add(new(
                ModuleManifestViolationReason.InvalidUiMetadata,
                map.LocationOf("ui"),
                "i18n keys must be '{actionId}.ui.fields.{field}.label', '.description' or '.placeholder', "
                    + "and enum label keys must start with '{actionId}.ui.'."));
            return false;
        }
    }

    private static JsonDocument? ReadSchema(
        ManifestMap map,
        string key,
        ICollection<ModuleManifestViolation> actionViolations)
    {
        if (map.GetOpenMap(key) is { } schema)
        {
            return JsonSerializer.SerializeToDocument(schema);
        }

        map.ReportMissing(key, actionViolations);
        return null;
    }

    private static List<ActionExample>? ReadExamples(
        ManifestMap map,
        ICollection<ModuleManifestViolation> moduleViolations)
    {
        const string examplesKey = "examples";
        return map.GetList(examplesKey)
            ?.Select((item, index) => ReadExample(item, $"{map.LocationOf(examplesKey)}[{index}]", moduleViolations))
            .OfType<ActionExample>()
            .ToList();
    }

    private static ActionExample? ReadExample(
        object? item,
        string location,
        ICollection<ModuleManifestViolation> moduleViolations)
    {
        if (ManifestMap.Create(item, location, moduleViolations, ExampleKeys) is not { } example)
        {
            return null;
        }

        var title = example.GetString("title");
        if (string.IsNullOrWhiteSpace(title))
        {
            example.ReportMissing("title", moduleViolations);
        }

        var input = example.GetOpenMap("input");
        if (input is null)
        {
            example.ReportMissing("input", moduleViolations);
        }

        return string.IsNullOrWhiteSpace(title) || input is null
            ? null
            : new ActionExample(title, JsonSerializer.SerializeToDocument(input));
    }

    private static ActionUiMetadata? ReadUiMetadata(
        ManifestMap map,
        ICollection<ModuleManifestViolation> moduleViolations)
    {
        if (map.GetMap("ui", UiKeys) is not { } ui)
        {
            return null;
        }

        var fieldsLocation = ui.LocationOf("fields");
        var fields = ui.GetOpenMap("fields")?.ToDictionary(
            field => field.Key,
            field => ReadFieldHints(field.Value, ManifestLocation.Append(fieldsLocation, field.Key), moduleViolations),
            StringComparer.Ordinal);

        return new ActionUiMetadata(ui.GetStringList("fieldOrder"), fields, ReadEnumLabelKeys(ui, moduleViolations));
    }

    private static ActionFieldUiHints ReadFieldHints(
        object? value,
        string location,
        ICollection<ModuleManifestViolation> moduleViolations) =>
        ManifestMap.Create(value, location, moduleViolations, FieldHintKeys) is { } hints
            ? new ActionFieldUiHints(
                hints.GetString("widget"),
                hints.GetString("labelKey"),
                hints.GetString("descriptionKey"),
                hints.GetString("placeholderKey"),
                hints.GetBoolean("sensitive") ?? false)
            : new ActionFieldUiHints();

    private static Dictionary<string, string>? ReadEnumLabelKeys(
        ManifestMap ui,
        ICollection<ModuleManifestViolation> moduleViolations)
    {
        const string enumLabelKeysKey = "enumLabelKeys";
        if (ui.GetOpenMap(enumLabelKeysKey) is not { } labels)
        {
            return null;
        }

        // ここで開いたマップのキーをそのまま許し、値が文字列かだけを確かめる。
        var typed = ManifestMap.Create(labels, ui.LocationOf(enumLabelKeysKey), moduleViolations, [.. labels.Keys])!;
        return labels.Keys.ToDictionary(key => key, key => typed.GetString(key) ?? string.Empty, StringComparer.Ordinal);
    }
}
