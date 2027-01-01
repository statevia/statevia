using Statevia.Core.Application.Services;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// <see cref="ExecutionViewMapper"/> が、DB 等に残る実行グラフ JSON（camelCase、ノードキーは <c>nodeId</c>）を
/// <see cref="ExecutionViewNodeDto"/>、<see cref="GraphPatchNodeDto"/>、および
/// <see cref="ExecutionWaitsResponse"/> に正しく射影することを検証する。
/// </summary>
public sealed class ExecutionViewMapperTests
{
    /// <summary>
    /// 永続化された camelCase の実行グラフ JSON を <see cref="ExecutionViewMapper.MapNodes"/> が解釈し、
    /// <see cref="ExecutionViewNodeDto.NodeId"/>（JSON の <c>nodeId</c>）、
    /// <see cref="ExecutionViewNodeDto.NodeName"/>、
    /// <see cref="ExecutionViewNodeDto.WorkerId"/>、
    /// <see cref="ExecutionViewNodeDto.Input"/> が取り込まれること。
    /// </summary>
    [Fact]
    public void MapNodes_maps_stateName_workerId_and_input_from_camelCase_json()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "nid-1",
                  "nodeName": "S1",
                  "nodeType": "Task",
                  "startedAt": "2020-01-01T00:00:00Z",
                  "completedAt": null,
                  "fact": null,
                  "input": { "seed": true },
                  "occurrence": 1,
                  "workerId": "w-9",
                  "waitKey": null,
                  "canceledByExecution": false
                }
              ]
            }
            """;

        // Act
        var nodes = ExecutionViewMapper.MapNodes(json);

        // Assert
        Assert.Single(nodes);
        Assert.Equal("nid-1", nodes[0].NodeId);
        Assert.Equal("S1", nodes[0].NodeName);
        Assert.Equal("w-9", nodes[0].WorkerId);
        Assert.True(nodes[0].Input.HasValue);
        var inputElement = nodes[0].Input!.Value;
        Assert.Equal(JsonValueKind.Object, inputElement.ValueKind);
        Assert.True(inputElement.TryGetProperty("seed", out var p) && p.GetBoolean());
    }

    /// <summary>
    /// グラフパッチ用 JSON を <see cref="ExecutionViewMapper.MapGraphPatchNodes"/> が解釈し、
    /// <see cref="GraphPatchNodeDto.NodeId"/>、
    /// <see cref="GraphPatchNodeDto.NodeName"/>、
    /// <see cref="GraphPatchNodeDto.WorkerId"/> が取り込まれること。
    /// </summary>
    [Fact]
    public void MapGraphPatchNodes_includes_stateName_and_workerId()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "nid-1",
                  "nodeName": "S1",
                  "nodeType": "Task",
                  "startedAt": "2020-01-01T00:00:00Z",
                  "completedAt": null,
                  "fact": null,
                  "occurrence": 1,
                  "workerId": "w-9",
                  "waitKey": null,
                  "canceledByExecution": false
                }
              ]
            }
            """;

        // Act
        var patch = ExecutionViewMapper.MapGraphPatchNodes(json);

        // Assert
        Assert.Single(patch);
        Assert.Equal("nid-1", patch[0].NodeId);
        Assert.Equal("S1", patch[0].NodeName);
        Assert.Equal("w-9", patch[0].WorkerId);
    }

    /// <summary>
    /// Wait ノードの <c>allowedEvents</c> を Read model に透過し、空白を除去することを検証する。
    /// </summary>
    [Fact]
    public void MapNodes_maps_allowedEvents_from_wait_node()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "wait-1",
                  "nodeName": "ApproveTask",
                  "nodeType": "Wait",
                  "startedAt": "2020-01-01T00:00:00Z",
                  "completedAt": null,
                  "fact": null,
                  "occurrence": 1,
                  "workerId": "w-1",
                  "waitKey": null,
                  "allowedEvents": [" approve ", "reject", ""],
                  "canceledByExecution": false
                }
              ]
            }
            """;

        // Act
        var nodes = ExecutionViewMapper.MapNodes(json);

        // Assert
        Assert.Single(nodes);
        Assert.Equal(["approve", "reject"], nodes[0].AllowedEvents);
        Assert.Null(nodes[0].WaitKey);
    }

    /// <summary>
    /// 未完了の複数イベント Wait が <see cref="ExecutionWaitItemDto"/> の
    /// <c>nodeId</c> / <c>nodeName</c> / <c>allowedEvents</c> になることを検証する。
    /// </summary>
    [Fact]
    public void MapActiveWaits_projects_multi_event_waiting_wait()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "wait-1",
                  "nodeName": "ApproveTask",
                  "nodeType": "Wait",
                  "startedAt": "2020-01-01T00:00:00Z",
                  "completedAt": null,
                  "fact": null,
                  "allowedEvents": ["approve", "reject"]
                }
              ]
            }
            """;

        // Act
        var response = ExecutionViewMapper.MapActiveWaits(json);

        // Assert
        Assert.Single(response.Waits);
        Assert.Equal("wait-1", response.Waits[0].NodeId);
        Assert.Equal("ApproveTask", response.Waits[0].NodeName);
        Assert.Equal(["approve", "reject"], response.Waits[0].AllowedEvents);
    }

    /// <summary>
    /// 単一イベント Wait は <c>allowedEvents</c> に 1 件だけ入り、<c>waitKey</c> キーは応答に出ないことを検証する。
    /// </summary>
    [Fact]
    public void MapActiveWaits_uses_allowedEvents_for_single_event_wait()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "wait-1",
                  "nodeName": "Hold",
                  "nodeType": "Wait",
                  "startedAt": "2020-01-01T00:00:00Z",
                  "completedAt": null,
                  "fact": null,
                  "waitKey": "go",
                  "allowedEvents": ["go"]
                }
              ]
            }
            """;

        // Act
        var response = ExecutionViewMapper.MapActiveWaits(json);
        var jsonText = JsonSerializer.Serialize(response);

        // Assert
        Assert.Single(response.Waits);
        Assert.Equal(["go"], response.Waits[0].AllowedEvents);
        Assert.DoesNotContain("waitKey", jsonText, StringComparison.Ordinal);
    }

    /// <summary>
    /// 完了済み Wait と Task / Start は未完了 Wait 一覧に含まれないことを検証する。
    /// </summary>
    [Fact]
    public void MapActiveWaits_excludes_completed_wait_and_non_wait_nodes()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "start-1",
                  "nodeName": "Start",
                  "nodeType": "Start",
                  "startedAt": "2020-01-01T00:00:00Z",
                  "completedAt": "2020-01-01T00:00:01Z",
                  "fact": "Completed"
                },
                {
                  "nodeId": "task-1",
                  "nodeName": "Work",
                  "nodeType": "Task",
                  "startedAt": "2020-01-01T00:00:01Z",
                  "completedAt": null,
                  "fact": null
                },
                {
                  "nodeId": "wait-done",
                  "nodeName": "DoneWait",
                  "nodeType": "Wait",
                  "startedAt": "2020-01-01T00:00:02Z",
                  "completedAt": "2020-01-01T00:00:03Z",
                  "fact": "Completed",
                  "allowedEvents": ["go"]
                },
                {
                  "nodeId": "wait-open",
                  "nodeName": "OpenWait",
                  "nodeType": "Wait",
                  "startedAt": "2020-01-01T00:00:04Z",
                  "completedAt": null,
                  "fact": null,
                  "allowedEvents": ["resume"]
                }
              ]
            }
            """;

        // Act
        var response = ExecutionViewMapper.MapActiveWaits(json);

        // Assert
        Assert.Single(response.Waits);
        Assert.Equal("wait-open", response.Waits[0].NodeId);
        Assert.Equal(["resume"], response.Waits[0].AllowedEvents);
    }

    /// <summary>
    /// Wait が無いグラフ、空オブジェクト、空 nodes は空配列になることを検証する。
    /// </summary>
    [Fact]
    public void MapActiveWaits_returns_empty_when_no_active_waits()
    {
        // Arrange / Act / Assert
        Assert.Empty(ExecutionViewMapper.MapActiveWaits("""{"nodes":[]}""").Waits);
        Assert.Empty(ExecutionViewMapper.MapActiveWaits("{}").Waits);
        Assert.Empty(ExecutionViewMapper.MapActiveWaits("").Waits);
    }

    /// <summary>
    /// allowedEvents 欠落または空の未完了 Wait は空配列を返し、null にしないことを検証する。
    /// </summary>
    [Fact]
    public void MapActiveWaits_normalizes_missing_allowedEvents_to_empty_array()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "wait-1",
                  "nodeName": "Hold",
                  "nodeType": "Wait",
                  "startedAt": "2020-01-01T00:00:00Z",
                  "completedAt": null,
                  "fact": null
                }
              ]
            }
            """;

        // Act
        var response = ExecutionViewMapper.MapActiveWaits(json);

        // Assert
        Assert.Single(response.Waits);
        Assert.NotNull(response.Waits[0].AllowedEvents);
        Assert.Empty(response.Waits[0].AllowedEvents);
    }

    /// <summary>空白だけのグラフ JSON は空のパッチで、終端ではない。</summary>
    [Fact]
    public void ReadGraphUpdate_returns_empty_when_json_is_whitespace()
    {
        // Arrange / Act
        var update = ExecutionViewMapper.ReadGraphUpdate("   ");

        // Assert
        Assert.Empty(update.Nodes);
        Assert.False(update.IsTerminal);
    }

    /// <summary>解釈できないグラフ JSON は空のパッチで、終端ではない。</summary>
    [Fact]
    public void ReadGraphUpdate_returns_empty_when_json_is_invalid()
    {
        // Arrange / Act
        var update = ExecutionViewMapper.ReadGraphUpdate("not-json");

        // Assert
        Assert.Empty(update.Nodes);
        Assert.False(update.IsTerminal);
    }

    /// <summary>完了した fact が Failed のノードは FAILED になり、実行グラフは終端とみなす。</summary>
    [Fact]
    public void ReadGraphUpdate_maps_failed_fact_to_failed_status()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "n1",
                  "fact": "Failed",
                  "completedAt": "2020-01-01T00:00:00Z"
                }
              ]
            }
            """;

        // Act
        var update = ExecutionViewMapper.ReadGraphUpdate(json);

        // Assert
        Assert.Equal("FAILED", Assert.Single(update.Nodes).Status);
        Assert.True(update.IsTerminal);
    }

    /// <summary>Joined のノードは SUCCEEDED になる。</summary>
    [Fact]
    public void ReadGraphUpdate_maps_joined_fact_to_succeeded_status()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "join",
                  "fact": "Joined",
                  "completedAt": "2020-01-01T00:00:00Z"
                }
              ]
            }
            """;

        // Act
        var update = ExecutionViewMapper.ReadGraphUpdate(json);

        // Assert
        Assert.Equal("SUCCEEDED", Assert.Single(update.Nodes).Status);
        Assert.True(update.IsTerminal);
    }

    /// <summary>未知の fact でも完了していれば SUCCEEDED になる。</summary>
    [Fact]
    public void ReadGraphUpdate_maps_unknown_fact_to_succeeded_status()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "n1",
                  "fact": "Paused",
                  "completedAt": "2020-01-01T00:00:00Z"
                },
                {
                  "nodeId": "n2",
                  "fact": null,
                  "completedAt": null
                }
              ],
              "edges": [
                { "from": "n1", "to": "n2" }
              ]
            }
            """;

        // Act
        var update = ExecutionViewMapper.ReadGraphUpdate(json);

        // Assert
        Assert.Equal("SUCCEEDED", update.Nodes[0].Status);
        Assert.False(update.IsTerminal);
    }

    /// <summary>失敗理由のある FAILED ノードは、コードと引数を <see cref="ExecutionViewNodeDto.Failure"/> に載せる。</summary>
    [Fact]
    public void MapNodes_maps_failure_code_and_arguments()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                {
                  "nodeId": "nid-1",
                  "nodeName": "Charge",
                  "nodeType": "Task",
                  "startedAt": "2020-01-01T00:00:00Z",
                  "completedAt": "2020-01-01T00:00:01Z",
                  "fact": "Failed",
                  "failure": { "code": "action.binding.unavailable", "arguments": { "slot": "pageSize", "bindingName": "order-page-size" } }
                }
              ]
            }
            """;

        // Act
        var node = Assert.Single(ExecutionViewMapper.MapNodes(json));

        // Assert
        Assert.Equal("FAILED", node.Status);
        Assert.Equal("action.binding.unavailable", node.Failure!.Code);
        Assert.Equal("pageSize", node.Failure.Arguments["slot"]);
        Assert.Equal("order-page-size", node.Failure.Arguments["bindingName"]);
    }

    /// <summary>failure の無い過去の FAILED ノードは、Failure が null のまま読め、応答 JSON にも failure が出ない。</summary>
    [Fact]
    public void MapNodes_without_failure_leaves_failure_null_and_omits_it_from_json()
    {
        // Arrange
        const string json =
            """
            { "nodes": [ { "nodeId": "nid-1", "nodeName": "Charge", "startedAt": "2020-01-01T00:00:00Z", "fact": "Failed" } ] }
            """;

        // Act
        var node = Assert.Single(ExecutionViewMapper.MapNodes(json));
        var serialized = JsonSerializer.Serialize(node, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        // Assert
        Assert.Null(node.Failure);
        Assert.DoesNotContain("failure", serialized, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>形の崩れた failure はノード一覧を壊さない。コードが文字列で無ければ null、文字列で無い引数は捨てる。</summary>
    [Fact]
    public void MapNodes_with_malformed_failure_keeps_nodes_and_drops_invalid_parts()
    {
        // Arrange
        const string json =
            """
            {
              "nodes": [
                { "nodeId": "nid-1", "nodeName": "A", "startedAt": "2020-01-01T00:00:00Z", "fact": "Failed", "failure": { "code": 42 } },
                { "nodeId": "nid-2", "nodeName": "B", "startedAt": "2020-01-01T00:00:00Z", "fact": "Failed", "failure": { "code": "action.failed", "arguments": { "slot": 1, "bindingName": "ok-name" } } }
              ]
            }
            """;

        // Act
        var nodes = ExecutionViewMapper.MapNodes(json);

        // Assert
        Assert.Equal(2, nodes.Count);
        Assert.Null(nodes[0].Failure);
        Assert.Equal("action.failed", nodes[1].Failure!.Code);
        Assert.Equal("ok-name", Assert.Single(nodes[1].Failure!.Arguments).Value);
    }
}
