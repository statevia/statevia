import { describe, expect, it } from "vitest";
import { mergeGraph } from "@/features/executions/lib/mergeGraph";
import type { ExecutionNodeDTO, ExecutionView } from "@/features/executions/types";
import { getGraphDefinition } from "@/features/executions/graphs/registry";
import type { GraphDefinition } from "@/features/executions/graphs/types";

function execution(nodes: ExecutionNodeDTO[], graphId = "g-1"): ExecutionView {
  return {
    displayId: "ex-1",
    resourceId: "res-1",
    status: "ACTIVE",
    startedAt: "2026-01-01T00:00:00Z",
    cancelRequested: false,
    waiting: false,
    graphId,
    nodes,
    runtimeEdges: []
  };
}

describe("mergeGraph", () => {
  it("definition があるとき定義ベースのマージを返す", () => {
    // Arrange
    const def = getGraphDefinition("hello")!;
    const exec = execution(
      [{ nodeId: "start", nodeType: "Start", status: "RUNNING", occurrence: 1, workerId: "w-1", waitKey: null, canceledByExecution: false }],
      "hello"
    );

    // Act
    const result = mergeGraph(exec, def);

    // Assert
    expect(result.graphId).toBe("hello");
    expect(result.isDefinitionBased).toBe(true);
    expect(result.nodes).toHaveLength(def.nodes.length);
    expect(result.edges).toHaveLength(def.edges.length);
    const startNode = result.nodes.find((n) => n.name === "start");
    expect(startNode?.status).toBe("RUNNING");
    expect(startNode?.occurrence).toBe(1);
    expect(startNode?.workerId).toBe("w-1");
    expect(startNode?.nodeId).toBe("start");
  });

  it("execution に無い定義ノードは IDLE にする", () => {
    // Arrange
    const def = getGraphDefinition("hello")!;
    const exec = execution([], "hello");

    // Act
    const result = mergeGraph(exec, def);

    // Assert
    expect(result.nodes.every((n) => n.status === "IDLE" && n.occurrence === 0)).toBe(true);
    expect(result.nodes.some((n) => n.name === "task-a" && n.label === "Task A")).toBe(true);
  });

  it("definition が null のとき execution のみのマージを返す", () => {
    // Arrange
    const exec = execution([
      { nodeId: "n-1", nodeType: "TASK", status: "RUNNING", occurrence: 1, workerId: "w-1", waitKey: null, canceledByExecution: false }
    ]);

    // Act
    const result = mergeGraph(exec, null);

    // Assert
    expect(result.graphId).toBe("g-1");
    expect(result.isDefinitionBased).toBe(false);
    expect(result.nodes).toHaveLength(1);
    expect(result.nodes[0].name).toBe("n-1");
    expect(result.nodes[0].nodeId).toBe("n-1");
    expect(result.nodes[0].label).toBe("n-1");
    expect(result.nodes[0].status).toBe("RUNNING");
    expect(result.edges).toHaveLength(0);
    expect(result.groups).toEqual([]);
    expect(result.meta).toEqual({ direction: "TB" });
  });

  it("定義の edges を id と kind でマッピングする", () => {
    // Arrange
    const def = getGraphDefinition("hello")!;
    const exec = execution([], "hello");

    // Act
    const result = mergeGraph(exec, def);

    // Assert
    const forkEdge = result.edges.find((e) => e.from === "fork-1" && e.to === "task-b");
    expect(forkEdge?.id).toContain("fork-1");
    expect(forkEdge?.kind).toBe("fork");

    const resumeEdge = result.edges.find((e) => e.from === "task-c" && e.to === "join-1");
    expect(resumeEdge?.edgeType).toBe("Resume");
    expect(resumeEdge?.eventName).toBe("DoneC");
  });

  it("runtimeEdges と一致する定義エッジに traversed=true を付与する", () => {
    const def = getGraphDefinition("hello")!;
    const exec = {
      ...execution([], "hello"),
      runtimeEdges: [{ from: "start", to: "task-a", type: 0 }]
    };

    const result = mergeGraph(exec, def);
    const startToTaskA = result.edges.find((e) => e.from === "start" && e.to === "task-a");
    const taskAToFork = result.edges.find((e) => e.from === "task-a" && e.to === "fork-1");
    expect(startToTaskA?.traversed).toBe(true);
    expect(taskAToFork?.traversed).toBe(false);
  });

  it("runtime nodeId が実行時IDでも nodeName ベースで定義ノード/エッジへマージできる", () => {
    const def = getGraphDefinition("hello")!;
    const exec = execution(
      [
        {
          nodeId: "rt-start-1",
          nodeName: "start",
          nodeType: "Start",
          status: "SUCCEEDED",
          occurrence: 1,
          workerId: null,
          waitKey: null,
          canceledByExecution: false
        },
        {
          nodeId: "rt-task-a-1",
          nodeName: "task-a",
          nodeType: "Task",
          status: "RUNNING",
          occurrence: 1,
          workerId: null,
          waitKey: null,
          canceledByExecution: false
        }
      ],
      "hello"
    );
    exec.runtimeEdges = [{ from: "rt-start-1", to: "rt-task-a-1", type: 0 }];

    const result = mergeGraph(exec, def);
    const startNode = result.nodes.find((n) => n.name === "start");
    const taskANode = result.nodes.find((n) => n.name === "task-a");
    const startToTaskA = result.edges.find((e) => e.from === "start" && e.to === "task-a");

    expect(startNode?.status).toBe("SUCCEEDED");
    expect(taskANode?.status).toBe("RUNNING");
    expect(startNode?.nodeId).toBe("rt-start-1");
    expect(taskANode?.nodeId).toBe("rt-task-a-1");
    expect(startToTaskA?.traversed).toBe(true);
  });

  it("execution に対応ノードがないとき定義の nodeName が nodeName にフォールバックする", () => {
    const def: GraphDefinition = {
      graphId: "custom-split",
      nodes: [{ nodeName: "canvas-n1", nodeType: "Task" }],
      edges: []
    };
    const exec = execution([], "custom-split");

    const result = mergeGraph(exec, def);

    expect(result.nodes).toHaveLength(1);
    expect(result.nodes[0].name).toBe("canvas-n1");
    expect(result.nodes[0].nodeId).toBe("canvas-n1");
    expect(result.nodes[0].nodeName).toBe("canvas-n1");
  });

  it("実行ノードに nodeName があるときマージ結果の nodeName に反映する", () => {
    const def = getGraphDefinition("hello")!;
    const exec = execution(
      [
        {
          nodeId: "start",
          nodeName: "startStateApi",
          nodeType: "Start",
          status: "RUNNING",
          occurrence: 1,
          workerId: null,
          waitKey: null,
          canceledByExecution: false
        }
      ],
      "hello"
    );

    const result = mergeGraph(exec, def);
    const mergedStart = result.nodes.find((n) => n.name === "start");
    expect(mergedStart?.nodeName).toBe("startStateApi");
  });

  it("循環で同名 Wait が複数あるとき WAITING のランタイム行を定義ノードへマージする", () => {
    // Arrange: 定義グラフは 1 ノードだが実行は occurrence 1 完了 + occurrence 2 待機
    const def: GraphDefinition = {
      graphId: "cyclic-wait",
      nodes: [{ nodeName: "cycle.decide", nodeType: "Wait", label: "Decide" }],
      edges: []
    };
    const exec = execution(
      [
        {
          nodeId: "decide-old",
          nodeName: "cycle.decide",
          nodeType: "Wait",
          status: "SUCCEEDED",
          occurrence: 1,
          workerId: null,
          waitKey: null,
          allowedEvents: ["Again", "Finish"],
          canceledByExecution: false
        },
        {
          nodeId: "decide-new",
          nodeName: "cycle.decide",
          nodeType: "Wait",
          status: "WAITING",
          occurrence: 2,
          workerId: null,
          waitKey: null,
          allowedEvents: ["Again", "Finish"],
          canceledByExecution: false
        }
      ],
      "cyclic-wait"
    );

    // Act
    const result = mergeGraph(exec, def);
    const decide = result.nodes.find((n) => n.name === "cycle.decide");

    // Assert
    expect(result.nodes).toHaveLength(1);
    expect(decide?.status).toBe("WAITING");
    expect(decide?.nodeId).toBe("decide-new");
    expect(decide?.occurrence).toBe(2);
  });
});

describe("mergeGraph (境界値)", () => {
  it("execution.nodes が空・definition ありのときは定義の全ノードが IDLE", () => {
    // Arrange
    const def = getGraphDefinition("hello")!;
    const exec = execution([], "hello");

    // Act
    const result = mergeGraph(exec, def);

    // Assert
    expect(result.nodes).toHaveLength(def.nodes.length);
    expect(result.nodes.every((n) => n.status === "IDLE")).toBe(true);
  });

  it("definition のノードに label が無いとき name を label に (mergeGraph L78-79)", () => {
    // Arrange
    const def: GraphDefinition = {
      graphId: "custom",
      nodes: [{ nodeName: "n1", nodeType: "TASK" }],
      edges: []
    };
    const exec = execution([], "custom");

    // Act
    const result = mergeGraph(exec, def);

    // Assert
    expect(result.nodes).toHaveLength(1);
    expect(result.nodes[0].label).toBe("n1");
  });

  it("definition.meta が merged に引き継がれる", () => {
    const def: GraphDefinition = {
      graphId: "custom",
      nodes: [{ nodeName: "n1", nodeType: "TASK" }],
      edges: [],
      meta: { layout: { n1: { x: 5, y: 6 } } }
    };
    const result = mergeGraph(execution([], "custom"), def);
    expect(result.meta?.layout?.n1).toEqual({ x: 5, y: 6 });
  });

  it("definition が nodes/edges 空の最小定義でも merge は実行可能（別モジュールの型のためモック相当）", () => {
    // Arrange: 実在する hello は空でないので、execution のみで definition null の境界は既存テストで実施済み
    const exec = execution([]);

    // Act
    const result = mergeGraph(exec, null);

    // Assert
    expect(result.nodes).toHaveLength(0);
    expect(result.edges).toHaveLength(0);
    expect(result.isDefinitionBased).toBe(false);
  });
});
