using Statevia.Core.Application.Services;
using Statevia.Core.Engine.ExecutionGraphs;
using System.Text.Json.Nodes;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>親 graph の論理 Fork/Join 合成。</summary>
public sealed class PhysicalForkGraphComposerTests
{
    /// <summary>子ノードを親へ載せ、Fork 辺と workerId を引き継ぐ。</summary>
    [Fact]
    public void Compose_MergesChildNodesAndForkEdges_PreservingWorkerId()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {
                  "nodeId": "fork0001",
                  "nodeName": "ForkSrc",
                  "nodeType": "Task",
                  "startedAt": "2026-08-07T00:00:00Z",
                  "completedAt": "2026-08-07T00:00:01Z",
                  "fact": "Completed",
                  "occurrence": 1,
                  "workerId": "parent-worker"
                },
                {
                  "nodeId": "join0001",
                  "nodeName": "Join1",
                  "nodeType": "Join",
                  "startedAt": "2026-08-07T00:00:02Z",
                  "completedAt": "2026-08-07T00:00:03Z",
                  "fact": "Joined",
                  "occurrence": 1,
                  "workerId": "parent-worker"
                }
              ],
              "edges": []
            }
            """;
        const string childJson = """
            {
              "nodes": [
                {
                  "nodeId": "child001",
                  "nodeName": "A",
                  "nodeType": "Task",
                  "startedAt": "2026-08-07T00:00:01Z",
                  "completedAt": "2026-08-07T00:00:02Z",
                  "fact": "Completed",
                  "occurrence": 2,
                  "workerId": "child-worker-a"
                }
              ],
              "edges": []
            }
            """;

        // Act
        var composed = PhysicalForkGraphComposer.Compose(
            parentJson,
            [new PhysicalForkGraphComposer.BranchGraph("fork0001", "join0001", "A", childJson)]);

        // Assert
        var root = JsonNode.Parse(composed)!.AsObject();
        var nodes = root["nodes"]!.AsArray();
        Assert.Equal(3, nodes.Count);

        var childNode = nodes.OfType<JsonObject>()
            .Single(n => n["nodeId"]!.GetValue<string>() == "child001");
        Assert.Equal("child-worker-a", childNode["workerId"]!.GetValue<string>());
        Assert.Equal(2, childNode["occurrence"]!.GetValue<int>());

        var edges = root["edges"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "fork0001"
                && e["to"]!.GetValue<string>() == "child001"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Fork);
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "child001"
                && e["to"]!.GetValue<string>() == "join0001"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Join);
    }

    /// <summary>
    /// ネスト時、親 Fork は枝先頭のみへ Fork 辺、内側 Join→外側 Join は Next（Join 辺にしない）。
    /// </summary>
    [Fact]
    public void Compose_WhenNestedFork_DoesNotAddExtraJoinInletsBeyondBranchHeads()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"outer-fork","nodeName":"OuterFork","nodeType":"Fork"},
                {"nodeId":"outer-join","nodeName":"OuterJoin","nodeType":"Join"}
              ],
              "edges": []
            }
            """;
        // 内側合成済み: OuterFork 枝先頭 InnerFork + InnerA/B + InnerJoin
        const string nestedChildJson = """
            {
              "nodes": [
                {"nodeId":"inner-fork","nodeName":"InnerFork","nodeType":"Fork"},
                {"nodeId":"inner-a","nodeName":"InnerA","nodeType":"Task"},
                {"nodeId":"inner-b","nodeName":"InnerB","nodeType":"Task"},
                {"nodeId":"inner-join","nodeName":"InnerJoin","nodeType":"Join"}
              ],
              "edges": [
                {"from":"inner-fork","to":"inner-a","type":1},
                {"from":"inner-fork","to":"inner-b","type":1},
                {"from":"inner-a","to":"inner-join","type":2},
                {"from":"inner-b","to":"inner-join","type":2}
              ]
            }
            """;
        const string fastChildJson = """
            {"nodes":[{"nodeId":"outer-fast","nodeName":"OuterFast","nodeType":"Task"}],"edges":[]}
            """;

        // Act
        var composed = PhysicalForkGraphComposer.Compose(
            parentJson,
            [
                new PhysicalForkGraphComposer.BranchGraph(
                    "outer-fork", "outer-join", "OuterFast", fastChildJson),
                new PhysicalForkGraphComposer.BranchGraph(
                    "outer-fork", "outer-join", "InnerFork", nestedChildJson)
            ]);

        // Assert
        var edges = JsonNode.Parse(composed)!["edges"]!.AsArray().OfType<JsonObject>().ToList();

        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "outer-fork"
                && e["to"]!.GetValue<string>() == "outer-fast"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Fork);
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "outer-fork"
                && e["to"]!.GetValue<string>() == "inner-fork"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Fork);
        // 定義にない「OuterFork → InnerA」は付けない
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "outer-fork"
                && e["to"]!.GetValue<string>() == "inner-a");
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "outer-fork"
                && e["to"]!.GetValue<string>() == "inner-b");

        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "outer-fast"
                && e["to"]!.GetValue<string>() == "outer-join"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Join);
        // 内側 Join → 外側 Join は Next（余分な Join 合流枝に見せない）
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "inner-join"
                && e["to"]!.GetValue<string>() == "outer-join"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Next);
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "inner-join"
                && e["to"]!.GetValue<string>() == "outer-join"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Join);
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "inner-a"
                && e["to"]!.GetValue<string>() == "outer-join");
    }

    /// <summary>
    /// 枝先頭が action でその先に内側 Fork があるとき、親 Fork は mid だけへ張り inner.a を幽霊枝にしない。
    /// </summary>
    [Fact]
    public void Compose_WhenInnerForkAfterMidAction_DoesNotAttachInnerLeavesToOuterForkOrJoin()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"outer-fork","nodeName":"outer.fork","nodeType":"Fork"},
                {"nodeId":"outer-join","nodeName":"outer.join","nodeType":"Join"}
              ],
              "edges": []
            }
            """;
        const string midChildJson = """
            {
              "nodes": [
                {"nodeId":"mid-1","nodeName":"mid","nodeType":"Task"},
                {"nodeId":"inner-fork","nodeName":"inner.fork","nodeType":"Fork"},
                {"nodeId":"inner-a","nodeName":"inner.a","nodeType":"Task"},
                {"nodeId":"inner-b","nodeName":"inner.b","nodeType":"Task"},
                {"nodeId":"inner-join","nodeName":"inner.join","nodeType":"Join"}
              ],
              "edges": [
                {"from":"mid-1","to":"inner-fork","type":0},
                {"from":"inner-fork","to":"inner-a","type":1},
                {"from":"inner-fork","to":"inner-b","type":1},
                {"from":"inner-a","to":"inner-join","type":2},
                {"from":"inner-b","to":"inner-join","type":2}
              ]
            }
            """;
        const string fastChildJson = """
            {"nodes":[{"nodeId":"outer-fast","nodeName":"outer.fast","nodeType":"Task"}],"edges":[]}
            """;

        // Act
        var composed = PhysicalForkGraphComposer.Compose(
            parentJson,
            [
                new PhysicalForkGraphComposer.BranchGraph(
                    "outer-fork", "outer-join", "outer.fast", fastChildJson),
                new PhysicalForkGraphComposer.BranchGraph(
                    "outer-fork", "outer-join", "mid", midChildJson)
            ]);

        // Assert
        var edges = JsonNode.Parse(composed)!["edges"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "outer-fork"
                && e["to"]!.GetValue<string>() == "mid-1"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Fork);
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "outer-fork"
                && e["to"]!.GetValue<string>() == "inner-a");
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "mid-1"
                && e["to"]!.GetValue<string>() == "outer-join");
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "inner-join"
                && e["to"]!.GetValue<string>() == "outer-join"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Next);
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "inner-a"
                && e["to"]!.GetValue<string>() == "outer-join");
    }

    /// <summary>
    /// 内側合成が Fork+Join のみ（子辺なし）でも、InnerFork→OuterJoin の幽霊辺を付けない。
    /// </summary>
    [Fact]
    public void Compose_WhenNestedForkChildHasNoInnerEdges_DoesNotJoinFromInnerForkToOuterJoin()
    {
        // Arrange: 再帰合成前の内側親スナップショット相当（edges 空）
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"outer-fork","nodeName":"OuterFork","nodeType":"Fork"},
                {"nodeId":"outer-join","nodeName":"OuterJoin","nodeType":"Join"}
              ],
              "edges": []
            }
            """;
        const string nestedChildWithoutInnerEdges = """
            {
              "nodes": [
                {"nodeId":"inner-fork","nodeName":"InnerFork","nodeType":"Fork"},
                {"nodeId":"inner-join","nodeName":"InnerJoin","nodeType":"Join"}
              ],
              "edges": []
            }
            """;
        const string fastChildJson = """
            {"nodes":[{"nodeId":"outer-fast","nodeName":"OuterFast","nodeType":"Task"}],"edges":[]}
            """;

        // Act
        var composed = PhysicalForkGraphComposer.Compose(
            parentJson,
            [
                new PhysicalForkGraphComposer.BranchGraph(
                    "outer-fork", "outer-join", "OuterFast", fastChildJson),
                new PhysicalForkGraphComposer.BranchGraph(
                    "outer-fork", "outer-join", "InnerFork", nestedChildWithoutInnerEdges)
            ]);

        // Assert
        var edges = JsonNode.Parse(composed)!["edges"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "inner-fork"
                && e["to"]!.GetValue<string>() == "outer-join");
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "inner-join"
                && e["to"]!.GetValue<string>() == "outer-join"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Next);
    }

    /// <summary>循環で同名 Join が複数でも、各 Fork 訪問の Join nodeId に辺が付く。</summary>
    [Fact]
    public void Compose_WhenCyclicForkJoin_AttachesJoinEdgesToVisitSpecificNodeIds()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {
                  "nodeId": "fork-v1",
                  "nodeName": "Fork1",
                  "nodeType": "Fork",
                  "startedAt": "2026-08-07T00:00:00Z",
                  "completedAt": "2026-08-07T00:00:01Z"
                },
                {
                  "nodeId": "join-v1",
                  "nodeName": "Join1",
                  "nodeType": "Join",
                  "startedAt": "2026-08-07T00:00:10Z",
                  "completedAt": "2026-08-07T00:00:11Z"
                },
                {
                  "nodeId": "task2-v1",
                  "nodeName": "Task2",
                  "nodeType": "Task",
                  "startedAt": "2026-08-07T00:00:12Z",
                  "completedAt": "2026-08-07T00:00:13Z"
                },
                {
                  "nodeId": "fork-v2",
                  "nodeName": "Fork1",
                  "nodeType": "Fork",
                  "startedAt": "2026-08-07T00:00:14Z",
                  "completedAt": "2026-08-07T00:00:15Z"
                },
                {
                  "nodeId": "join-v2",
                  "nodeName": "Join1",
                  "nodeType": "Join",
                  "startedAt": "2026-08-07T00:00:20Z",
                  "completedAt": "2026-08-07T00:00:21Z"
                }
              ],
              "edges": []
            }
            """;
        const string childV1 = """
            {"nodes":[{"nodeId":"task1-v1","nodeName":"Task1","nodeType":"Task"}],"edges":[]}
            """;
        const string childV2 = """
            {"nodes":[{"nodeId":"task1-v2","nodeName":"Task1","nodeType":"Task"}],"edges":[]}
            """;

        var joinV1 = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork-v1", "Join1");
        var joinV2 = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork-v2", "Join1");

        // Act
        var composed = PhysicalForkGraphComposer.Compose(
            parentJson,
            [
                new PhysicalForkGraphComposer.BranchGraph("fork-v1", joinV1!, "Task1", childV1),
                new PhysicalForkGraphComposer.BranchGraph("fork-v2", joinV2!, "Task1", childV2)
            ]);

        // Assert
        Assert.Equal("join-v1", joinV1);
        Assert.Equal("join-v2", joinV2);

        var edges = JsonNode.Parse(composed)!["edges"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "task1-v1"
                && e["to"]!.GetValue<string>() == "join-v1"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Join);
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "task1-v2"
                && e["to"]!.GetValue<string>() == "join-v2"
                && e["type"]!.GetValue<int>() == (int)EdgeType.Join);
        Assert.DoesNotContain(
            edges,
            e => e["from"]!.GetValue<string>() == "task1-v2"
                && e["to"]!.GetValue<string>() == "join-v1");
    }

    /// <summary>JoinNodeId が空のとき Join 辺を張らない。</summary>
    [Fact]
    public void Compose_WhenJoinNodeIdEmpty_SkipsJoinEdges()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"fork0001","nodeName":"Fork1"},
                {"nodeId":"join0001","nodeName":"Join1","nodeType":"Join"}
              ],
              "edges": []
            }
            """;
        const string childJson = """
            {"nodes":[{"nodeId":"child001","nodeName":"A"}],"edges":[]}
            """;

        // Act
        var composed = PhysicalForkGraphComposer.Compose(
            parentJson,
            [new PhysicalForkGraphComposer.BranchGraph("fork0001", "", "A", childJson)]);

        // Assert
        var edges = JsonNode.Parse(composed)!["edges"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(
            edges,
            e => e["from"]!.GetValue<string>() == "fork0001"
                && e["to"]!.GetValue<string>() == "child001");
        Assert.DoesNotContain(edges, e => e["type"]!.GetValue<int>() == (int)EdgeType.Join);
    }

    /// <summary>分岐が空のとき親 JSON をそのまま返す。</summary>
    [Fact]
    public void Compose_WhenNoBranches_ReturnsParentUnchanged()
    {
        // Arrange
        const string parentJson = """{"nodes":[{"nodeId":"a"}],"edges":[]}""";

        // Act
        var composed = PhysicalForkGraphComposer.Compose(parentJson, []);

        // Assert
        Assert.Equal(parentJson, composed);
    }

    /// <summary>不正な親 JSON は合成せずそのまま返す。</summary>
    [Fact]
    public void Compose_WhenParentJsonInvalid_ReturnsParentUnchanged()
    {
        // Arrange
        const string parentJson = "not-json";

        // Act
        var composed = PhysicalForkGraphComposer.Compose(
            parentJson,
            [new PhysicalForkGraphComposer.BranchGraph("f", "j", "A", """{"nodes":[],"edges":[]}""")]);

        // Assert
        Assert.Equal(parentJson, composed);
    }

    /// <summary>時刻が無い循環 Fork/Join は訪問インデックスで Join を対応付ける。</summary>
    [Fact]
    public void ResolveJoinNodeId_WhenNoTimestamps_UsesVisitIndex()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"fork-v1","nodeName":"Fork1","nodeType":"Fork"},
                {"nodeId":"join-v1","nodeName":"Join1","nodeType":"Join"},
                {"nodeId":"fork-v2","nodeName":"Fork1","nodeType":"Fork"},
                {"nodeId":"join-v2","nodeName":"Join1","nodeType":"Join"}
              ],
              "edges": []
            }
            """;

        // Act
        var joinV1 = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork-v1", "Join1");
        var joinV2 = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork-v2", "Join1");

        // Assert
        Assert.Equal("join-v1", joinV1);
        Assert.Equal("join-v2", joinV2);
    }

    /// <summary>Fork に時刻が無いとき visit index で Join を解決する。</summary>
    [Fact]
    public void ResolveJoinNodeId_WhenForkHasNoTime_UsesVisitIndex()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"fork-a","nodeName":"ForkSame"},
                {"nodeId":"fork-b","nodeName":"ForkSame"},
                {"nodeId":"join-a","nodeName":"JoinSame","nodeType":"Join","startedAt":"2026-01-01T00:00:00Z"},
                {"nodeId":"join-b","nodeName":"JoinSame","nodeType":"Join","startedAt":"2026-01-01T00:00:01Z"}
              ],
              "edges": []
            }
            """;

        // Act
        var joinForA = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork-a", "JoinSame");
        var joinForB = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork-b", "JoinSame");

        // Assert
        Assert.Equal("join-a", joinForA);
        Assert.Equal("join-b", joinForB);
    }

    /// <summary>空白の joinState は未解決。</summary>
    [Fact]
    public void ResolveJoinNodeId_WhenJoinStateBlank_ReturnsNull()
    {
        // Arrange
        const string parentJson = """
            {"nodes":[{"nodeId":"fork1","nodeName":"Fork1","nodeType":"Fork"}],"edges":[]}
            """;

        // Act
        var joinId = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork1", "  ");

        // Assert
        Assert.Null(joinId);
    }

    /// <summary>不明な forkNodeId は未解決。</summary>
    [Fact]
    public void ResolveJoinNodeId_WhenForkMissing_ReturnsNull()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"join1","nodeName":"Join1","nodeType":"Join"}
              ],
              "edges": []
            }
            """;

        // Act
        var joinId = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "missing-fork", "Join1");

        // Assert
        Assert.Null(joinId);
    }

    /// <summary>同名 Join 候補が無いときは未解決。</summary>
    [Fact]
    public void ResolveJoinNodeId_WhenNoJoinCandidates_ReturnsNull()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"fork1","nodeName":"Fork1","nodeType":"Fork"}
              ],
              "edges": []
            }
            """;

        // Act
        var joinId = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork1", "Join1");

        // Assert
        Assert.Null(joinId);
    }

    /// <summary>Fork の nodeName が欠けるときは先頭 Join 候補へフォールバックする。</summary>
    [Fact]
    public void ResolveJoinNodeId_WhenForkNodeNameMissing_ReturnsFirstJoinCandidate()
    {
        // Arrange
        const string parentJson = """
            {
              "nodes": [
                {"nodeId":"fork1","nodeType":"Fork"},
                {"nodeId":"join-a","nodeName":"Join1","nodeType":"Join"},
                {"nodeId":"join-b","nodeName":"Join1","nodeType":"Join"}
              ],
              "edges": []
            }
            """;

        // Act
        var joinId = PhysicalForkGraphComposer.ResolveJoinNodeId(parentJson, "fork1", "Join1");

        // Assert
        Assert.Equal("join-a", joinId);
    }
}
