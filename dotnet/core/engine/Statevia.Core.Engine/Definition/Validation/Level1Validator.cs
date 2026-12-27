using Statevia.Core.Engine.Engine;
using System.Collections;

namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>
/// レベル 1 検証：状態名・参照の整合性、自己遷移禁止、未定義状態参照の検出。
/// </summary>
public static class Level1Validator
{
    /// <summary>定義に書く input の深さの上限（50 段。論理キーの段数と、値に書いた配列・map の段数の合計）。</summary>
    /// <remarks>
    /// <para><c>a.b.c: x</c> は 3 段、<c>a.b: [[x]]</c> は 4 段と数える。ドットキーも実行時にはネストしたオブジェクトになり、深すぎると実行の記録を JSON に書けない。</para>
    /// <para>
    /// <c>System.Text.Json</c> は既定で 64 段までしか書かない。Checkpoint は input と output を 4〜6 段の中に包み、
    /// 最も深いのは Engine 単体の Fork の枝の範囲（6 段）なので、どこに置いても保存できるのは 58 段までになる。
    /// Join の input は枝の名前でさらに 1 段ずつ包み、Fork を入れ子にするとその数だけ増えるので、残りの 8 段をその分に充てる。
    /// </para>
    /// <para>YAML のネストの上限（<see cref="DefinitionYamlDeserializer.MaxNestingDepth"/>）と同じ値なので、ドットを使わない input がこの上限で拒否されることは無い。</para>
    /// <para>パス式で入る値の深さは実行時まで分からないので、ここでは数えない。</para>
    /// <para>読み込みではなくここで検査する。上限を入れる前に保存した版の実行を、再開・キャンセルできるようにするため。</para>
    /// </remarks>
    public const int MaxInputDepth = 50;

    /// <summary>ワークフロー定義を検証し、エラー一覧を返します（Structural フェーズのみ）。</summary>
    /// <param name="definition">ワークフロー定義。</param>
    /// <returns>検証結果。</returns>
    public static ValidationResult Validate(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return ValidationPipeline.Run(definition, ValidationPhase.Structural);
    }

    /// <summary>
    /// 空でない定義に対する状態グラフ検査（名前・遷移・Wait・Join・input/output・終端）。
    /// </summary>
    /// <remarks>
    /// 長すぎる名前があれば、それだけを報告して残りの検査をしない。残りのエラーは名前を複製するため。
    /// </remarks>
    /// <param name="definition">検証対象（状態 1 件以上）。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    internal static void CollectStateGraphErrors(WorkflowDefinition definition, BoundedErrorCollection<string> errors)
    {
        ValidateNameLengths(definition, errors);
        if (errors.Count > 0)
        {
            return;
        }

        var stateNames = new HashSet<string>(definition.States.Keys, StringComparer.OrdinalIgnoreCase);
        var terminalTransitionCount = 0;

        ValidateModuleAliases(definition, errors);

        foreach (var (stateName, stateDef) in definition.States)
        {
            if (errors.IsTruncated)
            {
                return;
            }

            ValidateStateName(stateName, errors);
            ValidateActionSegments(stateName, stateDef, errors);
            ValidateActionAndWait(stateName, stateDef, errors);
            ValidateActionAndJoin(stateName, stateDef, errors);
            WaitEventsValidator.Validate(stateName, stateDef, stateNames, errors);
            ValidateTransitions(stateName, stateDef, stateNames, errors, ref terminalTransitionCount);
            ValidateJoin(stateDef, stateNames, errors);
            ValidateStateInput(stateName, stateDef, errors);
            ValidateStateOutput(stateName, stateDef, errors);
        }

        if (terminalTransitionCount == 0)
        {
            errors.Add("At least one terminal transition (end: true) is required.");
        }

    }

    /// <summary>状態名と <c>on</c> のキーが <see cref="IdentifierCharset.StateNameMaxLength"/> 文字以内であることを検証する。</summary>
    /// <param name="definition">検証対象。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。長い名前は先頭だけを載せる。</param>
    private static void ValidateNameLengths(WorkflowDefinition definition, BoundedErrorCollection<string> errors)
    {
        foreach (var (stateName, stateDef) in definition.States)
        {
            if (stateName.Length > IdentifierCharset.StateNameMaxLength)
            {
                errors.Add(
                    $"State name '{ErrorMessagePreview.Of(stateName)}' is too long (maximum length is {IdentifierCharset.StateNameMaxLength} characters).");
            }

            foreach (var fact in (stateDef.On?.Keys ?? []).Where(static fact => fact.Length > IdentifierCharset.StateNameMaxLength))
            {
                errors.Add(
                    $"State '{ErrorMessagePreview.Of(stateName)}' on key '{ErrorMessagePreview.Of(fact)}' is too long (maximum length is {IdentifierCharset.StateNameMaxLength} characters).");
            }
        }
    }

    /// <summary>状態名が空でなく、ASCII 識別子であることを検証する。</summary>
    /// <param name="stateName">検証対象の状態名。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateStateName(string stateName, BoundedErrorCollection<string> errors)
    {
        if (string.IsNullOrWhiteSpace(stateName))
        {
            errors.Add("State name cannot be empty.");
            return;
        }

        var trimmedName = stateName.Trim();
        if (!IdentifierCharset.IsValid(trimmedName))
        {
            errors.Add($"State name '{trimmedName}' must be an ASCII identifier.");
        }
    }

    /// <summary>module alias が Identifier であることを検証する。</summary>
    private static void ValidateModuleAliases(WorkflowDefinition definition, BoundedErrorCollection<string> errors)
    {
        if (definition.Modules is null)
            return;

        foreach (var alias in definition.Modules.Keys)
        {
            var trimmedAlias = alias.Trim();
            if (!IdentifierCharset.IsValid(trimmedAlias))
            {
                errors.Add($"workflow.modules alias '{trimmedAlias}' must be an ASCII identifier.");
            }
        }
    }

    /// <summary>action の各ドット区切りセグメントが Identifier であることを検証する。</summary>
    private static void ValidateActionSegments(string stateName, StateDefinition stateDef, BoundedErrorCollection<string> errors)
    {
        if (string.IsNullOrWhiteSpace(stateDef.Action))
            return;

        var invalidSegments = stateDef.Action.Split('.')
            .Select(static segment => segment.Trim())
            .Where(static segment => !IdentifierCharset.IsValid(segment))
            .ToList();
        if (invalidSegments.Count == 0)
            return;

        errors.Add(
            $"State '{stateName}' action '{stateDef.Action}' contains a non-ASCII identifier segment.");
    }

    /// <summary>同一状態で <c>action</c> と <c>wait</c> が同時指定されていないことを検証する。</summary>
    /// <param name="stateName">検証対象の状態名。</param>
    /// <param name="stateDef">状態定義。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateActionAndWait(string stateName, StateDefinition stateDef, BoundedErrorCollection<string> errors)
    {
        if (stateDef.Wait != null && !string.IsNullOrWhiteSpace(stateDef.Action))
        {
            errors.Add($"State '{stateName}' cannot specify both wait and action.");
        }
    }

    /// <summary>同一状態で <c>action</c> と <c>join</c> が同時指定されていないことを検証する。</summary>
    /// <param name="stateName">検証対象の状態名。</param>
    /// <param name="stateDef">状態定義。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateActionAndJoin(string stateName, StateDefinition stateDef, BoundedErrorCollection<string> errors)
    {
        if (stateDef.Join != null && !string.IsNullOrWhiteSpace(stateDef.Action))
        {
            errors.Add($"State '{stateName}' cannot specify both join and action.");
        }
    }

    /// <summary>状態の <c>on</c> 遷移定義を走査し、各 fact の遷移ツリーを検証する。</summary>
    /// <param name="stateName">検証対象の状態名。</param>
    /// <param name="stateDef">状態定義。</param>
    /// <param name="stateNames">定義済み状態名の集合（参照先検証用）。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    /// <param name="terminalTransitionCount"><c>end: true</c> 遷移の件数（ワークフロー全体で集計）。</param>
    private static void ValidateTransitions(
        string stateName,
        StateDefinition stateDef,
        HashSet<string> stateNames,
        BoundedErrorCollection<string> errors,
        ref int terminalTransitionCount)
    {
        if (stateDef.On == null)
        {
            return;
        }

        foreach (var (fact, trans) in stateDef.On)
        {
            ValidateTransitionTree(
                stateName,
                $"on.{fact}",
                trans,
                stateNames,
                errors,
                isDefaultTransition: false,
                ref terminalTransitionCount);
        }
    }

    /// <summary>1 件の遷移定義（ネスト含む）の形状と参照先を再帰的に検証する。</summary>
    /// <param name="stateName">遷移を所有する状態名（自己遷移検出用）。</param>
    /// <param name="transitionPath">エラーメッセージ用の遷移パス（例: <c>on.Completed</c>、<c>on.Completed.cases[0]</c>）。</param>
    /// <param name="trans">検証対象の遷移定義。null のときは何もしない。</param>
    /// <param name="stateNames">定義済み状態名の集合。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    /// <param name="isDefaultTransition"><c>default</c> 配下の遷移を検証しているとき true。</param>
    /// <param name="terminalTransitionCount"><c>end: true</c> 遷移の件数（ワークフロー全体で集計）。</param>
    private static void ValidateTransitionTree(
        string stateName,
        string transitionPath,
        TransitionDefinition? trans,
        HashSet<string> stateNames,
        BoundedErrorCollection<string> errors,
        bool isDefaultTransition,
        ref int terminalTransitionCount)
    {
        if (trans is null)
        {
            return;
        }

        if (trans.End)
        {
            terminalTransitionCount++;
        }

        ValidateTransitionShape(transitionPath, trans, errors, isDefaultTransition);
        ValidateTransitionReferences(
            stateName,
            transitionPath,
            trans,
            stateNames,
            errors,
            ref terminalTransitionCount);
    }

    /// <summary>遷移形状検証用に算出したフラグ一式。</summary>
    /// <param name="HasNext"><c>next</c> が非空で定義されている。</param>
    /// <param name="HasFork"><c>fork</c> が非空の一覧として定義されている。</param>
    /// <param name="HasEnd"><c>end: true</c> が定義されている。</param>
    /// <param name="HasCases"><c>cases</c> が非空の一覧として定義されている。</param>
    /// <param name="HasDefault"><c>default</c> 遷移が定義されている。</param>
    /// <param name="UsesLinearForm"><c>next</c> / <c>fork</c> / <c>end</c> のいずれかが定義されている。</param>
    /// <param name="UsesConditionalForm"><c>cases</c> または <c>default</c> が定義されている。</param>
    /// <param name="LinearCount"><c>next</c> / <c>fork</c> / <c>end</c> のうち定義されている件数（0〜3）。</param>
    private readonly record struct TransitionShapeFlags(
        bool HasNext,
        bool HasFork,
        bool HasEnd,
        bool HasCases,
        bool HasDefault,
        bool UsesLinearForm,
        bool UsesConditionalForm,
        int LinearCount);

    /// <summary>遷移の構文形状（線形 next/fork/end と cases/default の組み合わせ）を検証する。</summary>
    /// <param name="transitionPath">エラーメッセージ用の遷移パス。</param>
    /// <param name="trans">検証対象の遷移定義。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    /// <param name="isDefaultTransition"><c>default</c> 配下の遷移を検証しているとき true。</param>
    private static void ValidateTransitionShape(
        string transitionPath,
        TransitionDefinition trans,
        BoundedErrorCollection<string> errors,
        bool isDefaultTransition)
    {
        var hasNext = !string.IsNullOrWhiteSpace(trans.Next);
        var hasFork = trans.Fork is { Count: > 0 };
        var hasEnd = trans.End;
        var hasCases = trans.Cases is { Count: > 0 };
        var hasDefault = trans.Default is not null;
        var shape = new TransitionShapeFlags(
            HasNext: hasNext,
            HasFork: hasFork,
            HasEnd: hasEnd,
            HasCases: hasCases,
            HasDefault: hasDefault,
            UsesLinearForm: hasNext || trans.Fork is not null || hasEnd,
            UsesConditionalForm: trans.Cases is not null || hasDefault,
            LinearCount: (hasNext ? 1 : 0) + (hasFork ? 1 : 0) + (hasEnd ? 1 : 0));

        if (trans.Fork is { Count: 0 })
        {
            errors.Add($"Transition '{transitionPath}' has empty fork target list.");
        }

        if (trans.Cases is { Count: 0 })
        {
            errors.Add($"Transition '{transitionPath}' has empty cases list.");
        }

        if (isDefaultTransition)
        {
            ValidateDefaultTransitionShape(transitionPath, shape.UsesConditionalForm, shape.LinearCount, errors);
            return;
        }

        ValidateNonDefaultTransitionShape(transitionPath, shape, errors);
    }

    /// <summary><c>default</c> 遷移が線形形式のみで、next/fork/end のいずれか 1 つだけを持つことを検証する。</summary>
    /// <param name="transitionPath">エラーメッセージ用の遷移パス。</param>
    /// <param name="usesConditionalForm">cases または default が定義されているとき true。</param>
    /// <param name="linearCount">next / fork / end のうち定義されている件数。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateDefaultTransitionShape(
        string transitionPath,
        bool usesConditionalForm,
        int linearCount,
        BoundedErrorCollection<string> errors)
    {
        if (usesConditionalForm)
        {
            errors.Add($"Transition '{transitionPath}' must not include cases/default inside default transition.");
        }

        if (linearCount != 1)
        {
            errors.Add($"Transition '{transitionPath}' must define exactly one of next/fork/end.");
        }
    }

    /// <summary>通常遷移（default 以外）の形状制約を検証する。</summary>
    /// <param name="transitionPath">エラーメッセージ用の遷移パス。</param>
    /// <param name="shape"><see cref="TransitionShapeFlags"/>。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateNonDefaultTransitionShape(
        string transitionPath,
        TransitionShapeFlags shape,
        BoundedErrorCollection<string> errors)
    {
        if (shape.UsesLinearForm && shape.UsesConditionalForm)
        {
            errors.Add($"Transition '{transitionPath}' cannot mix next/fork/end with cases/default.");
        }

        if (!shape.UsesLinearForm && !shape.UsesConditionalForm)
        {
            errors.Add($"Transition '{transitionPath}' must define next/fork/end or cases/default.");
        }

        if (shape.UsesLinearForm && !shape.UsesConditionalForm && shape.LinearCount != 1)
        {
            errors.Add($"Transition '{transitionPath}' must define exactly one of next/fork/end.");
        }

        if (shape.HasCases && !shape.HasDefault)
        {
            errors.Add($"Transition '{transitionPath}' requires default when cases are defined.");
        }

        if (!shape.HasCases && shape.HasDefault)
        {
            errors.Add($"Transition '{transitionPath}' cannot define default without cases.");
        }

        if (shape.HasEnd && (shape.HasNext || shape.HasFork))
        {
            errors.Add($"Transition '{transitionPath}' cannot combine end: true with next/fork.");
        }
    }

    /// <summary>遷移の参照先（next / fork / cases / default）を検証し、必要に応じて再帰する。</summary>
    /// <param name="stateName">遷移を所有する状態名。</param>
    /// <param name="transitionPath">エラーメッセージ用の遷移パス。</param>
    /// <param name="trans">検証対象の遷移定義。</param>
    /// <param name="stateNames">定義済み状態名の集合。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    /// <param name="terminalTransitionCount"><c>end: true</c> 遷移の件数（ワークフロー全体で集計）。</param>
    private static void ValidateTransitionReferences(
        string stateName,
        string transitionPath,
        TransitionDefinition trans,
        HashSet<string> stateNames,
        BoundedErrorCollection<string> errors,
        ref int terminalTransitionCount)
    {
        if (!string.IsNullOrWhiteSpace(trans.Next))
        {
            ValidateNextPointer(stateName, trans.Next, stateNames, errors);
        }

        if (trans.Fork is not null)
        {
            ValidateForkTransition(transitionPath, trans.Fork, stateNames, errors);
        }

        if (trans.Cases is not null)
        {
            ValidateTransitionCases(
                stateName,
                transitionPath,
                trans.Cases,
                stateNames,
                errors,
                ref terminalTransitionCount);
        }

        if (trans.Default is not null)
        {
            ValidateTransitionTree(
                stateName,
                $"{transitionPath}.default",
                trans.Default,
                stateNames,
                errors,
                isDefaultTransition: true,
                ref terminalTransitionCount);
        }
    }

    /// <summary>条件分岐 <c>cases</c> の各要素の <c>when</c> とネスト遷移を検証する。</summary>
    /// <param name="stateName">遷移を所有する状態名。</param>
    /// <param name="transitionPath">エラーメッセージ用の遷移パス。</param>
    /// <param name="cases">検証対象の case 一覧。</param>
    /// <param name="stateNames">定義済み状態名の集合。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    /// <param name="terminalTransitionCount"><c>end: true</c> 遷移の件数（ワークフロー全体で集計）。</param>
    private static void ValidateTransitionCases(
        string stateName,
        string transitionPath,
        IReadOnlyList<TransitionCaseDefinition> cases,
        HashSet<string> stateNames,
        BoundedErrorCollection<string> errors,
        ref int terminalTransitionCount)
    {
        for (var i = 0; i < cases.Count && !errors.IsTruncated; i++)
        {
            var transitionCase = cases[i];
            ValidateCondition(transitionPath, i, transitionCase.When, errors);
            ValidateTransitionTree(
                stateName,
                $"{transitionPath}.cases[{i}]",
                transitionCase.Transition,
                stateNames,
                errors,
                isDefaultTransition: false,
                ref terminalTransitionCount);
        }
    }

    /// <summary><c>next</c> 先が自己遷移でなく、定義済み状態を指すことを検証する。</summary>
    /// <param name="stateName">遷移を所有する状態名。</param>
    /// <param name="next"><c>next</c> で指定された状態名。</param>
    /// <param name="stateNames">定義済み状態名の集合。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateNextPointer(string stateName, string? next, HashSet<string> stateNames, BoundedErrorCollection<string> errors)
    {
        if (next == null)
        {
            return;
        }

        if (next.Equals(stateName, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Self-transition not allowed: {stateName} -> {stateName}");
        }

        if (!stateNames.Contains(next))
        {
            errors.Add($"Reference to unknown state: {next}");
        }
    }

    /// <summary><c>fork</c> の各分岐先が定義済み状態であることを検証する。</summary>
    /// <param name="transitionPath">エラーメッセージ用の遷移パス。</param>
    /// <param name="forkStates">fork 先の状態名一覧。</param>
    /// <param name="stateNames">定義済み状態名の集合。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateForkTransition(
        string transitionPath,
        IReadOnlyList<string> forkStates,
        HashSet<string> stateNames,
        BoundedErrorCollection<string> errors)
    {
        foreach (var forkState in forkStates.Where(fs => !stateNames.Contains(fs)))
        {
            errors.Add($"Fork references unknown state: {forkState} (transition '{transitionPath}')");
        }
    }

    /// <summary>条件式 <c>when</c> の path / op / value の妥当性を検証する。</summary>
    /// <param name="transitionPath">エラーメッセージ用の遷移パス。</param>
    /// <param name="caseIndex">cases 配列内のインデックス。</param>
    /// <param name="condition">検証対象の条件式。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateCondition(
        string transitionPath,
        int caseIndex,
        ConditionExpressionDefinition condition,
        BoundedErrorCollection<string> errors)
    {
        var whenPathError = string.IsNullOrWhiteSpace(condition.Path)
            ? $"Transition '{transitionPath}.cases[{caseIndex}]' has invalid when.path: {condition.Path}"
            : ExecutionContextReadPath.Classify(condition.Path) switch
            {
                ReadPathValidity.Valid => null,
                ReadPathValidity.InvalidCallPath =>
                    $"Transition '{transitionPath}.cases[{caseIndex}]' has invalid when.path: {condition.Path} ({ExecutionContextReadPath.FormatAllowedCallPathsHint()})",
                _ => $"Transition '{transitionPath}.cases[{caseIndex}]' has invalid when.path: {condition.Path}"
            };
        if (whenPathError is not null)
        {
            errors.Add(whenPathError);
        }

        if (string.IsNullOrWhiteSpace(condition.Op))
        {
            errors.Add($"Transition '{transitionPath}.cases[{caseIndex}]' requires non-empty when.op.");
            return;
        }

        if (!ConditionExpressionOperatorNormalizer.TryNormalize(condition.Op, out var op))
        {
            errors.Add(
                $"Transition '{transitionPath}.cases[{caseIndex}]' has unsupported when.op: '{condition.Op}'.");
            return;
        }

        switch (op)
        {
            case "EXISTS":
                if (condition.Value is not null)
                {
                    errors.Add(
                        $"Transition '{transitionPath}.cases[{caseIndex}]' with op 'exists' must not define value.");
                }

                break;
            case "BETWEEN":
                if (!TryGetCollectionItems(condition.Value, out var range) || range.Count != 2)
                {
                    errors.Add($"Transition '{transitionPath}.cases[{caseIndex}]' with op 'between' requires two-element array value.");
                }

                break;
            case "IN":
                if (!TryGetCollectionItems(condition.Value, out _))
                {
                    errors.Add($"Transition '{transitionPath}.cases[{caseIndex}]' with op 'in' requires array value.");
                }

                break;
        }
    }

    /// <summary>演算子 <c>between</c> / <c>in</c> 用に、値が列挙可能なコレクションかどうかを判定する。</summary>
    /// <param name="value">条件式の <c>value</c>。</param>
    /// <param name="items">列挙できた要素。失敗時は空リスト。</param>
    /// <returns>文字列以外の列挙可能オブジェクトとして解釈できたとき true。</returns>
    private static bool TryGetCollectionItems(object? value, out List<object?> items)
    {
        items = [];
        if (value is null || value is string || value is not IEnumerable enumerable)
        {
            return false;
        }

        foreach (var item in enumerable)
        {
            items.Add(item);
        }

        return true;
    }

    /// <summary><c>join.all</c> の各依存状態が定義済みであることを検証する。</summary>
    /// <param name="stateDef">状態定義。</param>
    /// <param name="stateNames">定義済み状態名の集合。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateJoin(StateDefinition stateDef, HashSet<string> stateNames, BoundedErrorCollection<string> errors)
    {
        if (stateDef.Join == null)
        {
            return;
        }

        foreach (var joinState in stateDef.Join.All.Where(js => !stateNames.Contains(js)))
        {
            errors.Add($"Join references unknown state: {joinState}");
        }
    }

    /// <summary>状態の <c>input</c> 指定（path または values）の妥当性を検証する。</summary>
    /// <param name="stateName">検証対象の状態名。</param>
    /// <param name="stateDef">状態定義。</param>
    /// <param name="errors">検出したエラーメッセージの蓄積先。</param>
    private static void ValidateStateInput(string stateName, StateDefinition stateDef, BoundedErrorCollection<string> errors)
    {
        var m = stateDef.Input;
        if (m == null)
        {
            return;
        }

        if (m.Path != null)
        {
            ValidateInputPath(stateName, m.Path, key: null, errors);
            return;
        }

        if (m.Values == null || m.Values.Count == 0)
        {
            errors.Add($"input must define path or values: {stateName}");
            return;
        }

        foreach (var (key, valueDef) in m.Values)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                errors.Add($"input key cannot be empty: {stateName}");
                continue;
            }

            if (CountKeySegments(key) + MeasureDepth(valueDef.Literal) > MaxInputDepth)
            {
                errors.Add(
                    $"input key '{ErrorMessagePreview.Of(key)}' is nested too deeply for state '{stateName}' (maximum depth is {MaxInputDepth}, counting dot-separated segments and nested values).");
            }

            if (valueDef.Path != null)
            {
                ValidateInputPath(stateName, valueDef.Path, key, errors);
            }
        }
    }

    /// <summary>論理キーをドットで区切った段数を数える。</summary>
    /// <remarks>空の区切りは数えない（<c>a..b</c> は 2 段）。<see cref="StateInputEvaluator"/> が組み立てるネストの段数と一致する。</remarks>
    private static int CountKeySegments(string key) =>
        key.Split('.', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>配列と map のネストの段数を数える（スカラーは 0、空の配列と map は 1）。</summary>
    /// <remarks>再帰の深さは、YAML のネストの上限（<see cref="DefinitionYamlDeserializer.MaxNestingDepth"/>）で抑えられている。</remarks>
    private static int MeasureDepth(object? value) =>
        value switch
        {
            string => 0,
            IDictionary map => 1 + map.Values.Cast<object?>().Select(MeasureDepth).DefaultIfEmpty().Max(),
            IEnumerable sequence => 1 + sequence.Cast<object?>().Select(MeasureDepth).DefaultIfEmpty().Max(),
            _ => 0
        };

    /// <summary>
    /// input の CallPath / SimpleJsonPath 妥当性を検証する。
    /// </summary>
    private static void ValidateInputPath(
        string stateName,
        string path,
        string? key,
        BoundedErrorCollection<string> errors)
    {
        var validity = ExecutionContextReadPath.Classify(path);
        if (validity is ReadPathValidity.Valid)
        {
            return;
        }

        var message = key is null
            ? $"input.path is invalid for state '{stateName}': {path}"
            : $"input.path is invalid for state '{stateName}' key '{key}': {path}";
        errors.Add(validity is ReadPathValidity.InvalidCallPath
            ? $"{message} ({ExecutionContextReadPath.FormatAllowedCallPathsHint()})"
            : message);
    }

    private static void ValidateStateOutput(string stateName, StateDefinition stateDef, BoundedErrorCollection<string> errors)
    {
        var output = stateDef.Output;
        if (output is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            errors.Add($"output cannot be empty for state '{stateName}'");
            return;
        }

        // CallPath は SimpleJsonPath 外のため、書き込み先としては明示拒否する。
        if (SysPathCall.IsValidCallPath(output) || SysPathCall.IsCallPathCandidate(output))
        {
            errors.Add(
                $"output must be under $.{ExecutionContextKeys.Vars} for state '{stateName}': {output} " +
                "(sys call paths are read-only)");
            return;
        }

        if (!SimpleJsonPath.IsValid(output))
        {
            errors.Add($"output path is invalid for state '{stateName}': {output}");
            return;
        }

        if (!ExecutionContextPathResolver.IsVarsWritePath(output))
        {
            // ArrayIndex を含む path は構文上 IsValid でも書き込み未対応。
            if (SimpleJsonPath.TryGetSegments(output, out var segments)
                && segments.Any(static s => s.Kind == PathSegmentKind.ArrayIndex))
            {
                errors.Add(
                    $"output path cannot contain array index for state '{stateName}': {output} " +
                    "(array index write is not supported)");
                return;
            }

            errors.Add(
                $"output must be under $.{ExecutionContextKeys.Vars} for state '{stateName}': {output}");
            return;
        }

        // 代入先のパスだけで深さの上限を超える定義は、実行すると必ず失敗する。
        if (RecordedValueDepth.GetVarsPathDepth(output) > RecordedValueDepth.MaxDepth)
        {
            errors.Add(
                $"output path is nested too deeply for state '{stateName}' " +
                $"(maximum depth is {RecordedValueDepth.MaxDepth} segments under $.{ExecutionContextKeys.Vars})");
        }
    }

}
