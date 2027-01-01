import { describe, expect, it } from "vitest";
import { getNodeWithFallback, type GraphData } from "@/features/executions/hooks/useGraphData";
import type { ExecutionNodeDTO, ExecutionView } from "@/features/executions/types";

function execution(nodes: ExecutionNodeDTO[]): ExecutionView {
  return {
    displayId: "ex-1",
    resourceId: "res-1",
    status: "ACTIVE",
    startedAt: "2026-01-01T00:00:00Z",
    cancelRequested: false,
    waiting: false,
    graphId: "g-1",
    nodes
  };
}

function graphData(mergedNodes: GraphData["mergedNodes"]): GraphData {
  return {
    graphId: "g-1",
    definitionBased: true,
    mergedNodes,
    nodes: [],
    edges: [],
    groups: []
  };
}

describe("getNodeWithFallback", () => {
  it("execution が null のとき null を返す", () => {
    // Arrange
    const graph = graphData([
      {
        name: "n-1",
        nodeId: "n-1",
        nodeName: "n-1",
        nodeType: "TASK",
        label: "n-1",
        status: "IDLE",
        occurrence: 0,
        workerId: null,
        waitKey: null,
        canceledByExecution: false
      }
    ]);

    // Act
    const result = getNodeWithFallback(null, graph, "n-1");

    // Assert
    expect(result).toBeNull();
  });

  it("nodeId が null のとき null を返す", () => {
    // Arrange
    const exec = execution([{ nodeId: "n-1", nodeType: "TASK", status: "IDLE", occurrence: 0, workerId: null, waitKey: null, canceledByExecution: false }]);

    // Act
    const result = getNodeWithFallback(exec, null, null);

    // Assert
    expect(result).toBeNull();
  });

  it("execution に存在するときランタイムノードを返す", () => {
    // Arrange
    const runtimeNode: ExecutionNodeDTO = {
      nodeId: "n-1",
      nodeType: "TASK",
      status: "RUNNING",
      occurrence: 2,
      workerId: "w-1",
      waitKey: null,
      canceledByExecution: false
    };
    const exec = execution([runtimeNode]);

    // Act
    const result = getNodeWithFallback(exec, null, "n-1");

    // Assert
    expect(result).toEqual(runtimeNode);
    expect(result?.workerId).toBe("w-1");
  });

  it("execution に無く graphData にあるときマージノードを返す", () => {
    // Arrange
    const exec = execution([]);
    const mergedNodes = [
      {
        name: "n-2",
        nodeId: "n-2",
        nodeName: "n-2",
        nodeType: "WAIT",
        label: "Wait",
        status: "IDLE" as const,
        occurrence: 0,
        workerId: null,
        waitKey: null,
        canceledByExecution: false
      }
    ];
    const graph = graphData(mergedNodes);

    // Act
    const result = getNodeWithFallback(exec, graph, "n-2");

    // Assert
    expect(result).not.toBeNull();
    expect(result?.nodeId).toBe("n-2");
    expect(result?.nodeType).toBe("WAIT");
    expect(result?.status).toBe("IDLE");
    expect(result?.workerId).toBeNull();
    expect(result?.nodeName).toBe("n-2");
  });

  it("nodeId が execution にも graphData にも無いとき null を返す", () => {
    // Arrange
    const exec = execution([{ nodeId: "n-1", nodeType: "TASK", status: "IDLE", occurrence: 0, workerId: null, waitKey: null, canceledByExecution: false }]);
    const graph = graphData([]);

    // Act
    const result = getNodeWithFallback(exec, graph, "n-unknown");

    // Assert
    expect(result).toBeNull();
  });

  it("グラフが定義ノード ID・ランタイムが UUID のとき nodeName でランタイムを返す（詳細の input 等を維持）", () => {
    const runtimeNode: ExecutionNodeDTO = {
      nodeId: "uuid-slow-step",
      nodeName: "slowStep",
      nodeType: "Task",
      status: "SUCCEEDED",
      occurrence: 1,
      workerId: "worker-1",
      waitKey: null,
      canceledByExecution: false,
      startedAt: "2026-01-01T12:00:00Z",
      completedAt: "2026-01-01T12:00:05Z",
      input: { x: 1 }
    };
    const exec = execution([runtimeNode]);
    const graph = graphData([
      {
        name: "slowStep",
        nodeId: "uuid-slow-step",
        nodeName: "slowStep",
        nodeType: "Task",
        label: "slowStep",
        status: "SUCCEEDED",
        occurrence: 1,
        workerId: "worker-1",
        waitKey: null,
        canceledByExecution: false
      }
    ]);

    const result = getNodeWithFallback(exec, graph, "slowStep");

    expect(result).toEqual(runtimeNode);
    expect(result?.startedAt).toBe("2026-01-01T12:00:00Z");
    expect(result?.workerId).toBe("worker-1");
  });

  it("両方にノードがあるときランタイムノードを優先する", () => {
    // Arrange
    const runtimeNode: ExecutionNodeDTO = { nodeId: "n-1", nodeType: "TASK", status: "RUNNING", occurrence: 1, workerId: "w-1", waitKey: null, canceledByExecution: false };
    const exec = execution([runtimeNode]);
    const graph = graphData([
      {
        name: "n-1",
        nodeId: "n-1",
        nodeName: "n-1",
        nodeType: "TASK",
        label: "n-1",
        status: "IDLE",
        occurrence: 0,
        workerId: null,
        waitKey: null,
        canceledByExecution: false
      }
    ]);

    // Act
    const result = getNodeWithFallback(exec, graph, "n-1");

    // Assert
    expect(result?.status).toBe("RUNNING");
    expect(result?.workerId).toBe("w-1");
  });
});

describe("getNodeWithFallback (境界値)", () => {
  it("nodeId が空文字のときは null を返す（!nodeId で弾かれる）", () => {
    // Arrange
    const exec = execution([{ nodeId: "n-1", nodeType: "TASK", status: "IDLE", occurrence: 0, workerId: null, waitKey: null, canceledByExecution: false }]);
    const graph = graphData([]);

    // Act
    const result = getNodeWithFallback(exec, graph, "");

    // Assert
    expect(result).toBeNull();
  });

  it("execution.nodes が空・graphData.mergedNodes にのみ存在するときマージノードを返す", () => {
    // Arrange
    const exec = execution([]);
    const graph = graphData([
      {
        name: "only-in-merged",
        nodeId: "only-in-merged",
        nodeName: "only-in-merged",
        nodeType: "TASK",
        label: "Merged",
        status: "IDLE" as const,
        occurrence: 0,
        workerId: "merged-worker",
        waitKey: null,
        canceledByExecution: false
      }
    ]);

    // Act
    const result = getNodeWithFallback(exec, graph, "only-in-merged");

    // Assert
    expect(result?.nodeId).toBe("only-in-merged");
    expect(result?.workerId).toBe("merged-worker");
  });

  it("graphData が null で execution にノードが無いときは null", () => {
    // Arrange
    const exec = execution([]);

    // Act
    const result = getNodeWithFallback(exec, null, "n-1");

    // Assert
    expect(result).toBeNull();
  });
});
