import { describe, expect, it } from "vitest";
import { buildExecutionView } from "@/features/executions/lib/executionView";
import type { ExecutionDTO, ExecutionGraphDTO } from "@/features/executions/types";

describe("buildExecutionView", () => {
  it("graph の conditionRouting を再評価せずそのまま保持する", () => {
    // Arrange
    const execution: ExecutionDTO = {
      displayId: "ex-1",
      resourceId: "r-1",
      graphId: "def-1",
      status: "ACTIVE",
      startedAt: "2026-01-01T00:00:00Z",
      cancelRequested: false,
      restartLost: false,
      waiting: false
    };
    const conditionRouting = {
      fact: "Completed",
      resolution: "matched_case",
      matchedCaseIndex: 0,
      caseEvaluations: [{ caseIndex: 0, matched: true }],
      evaluationErrors: []
    };
    const graph: ExecutionGraphDTO = {
      nodes: [
        {
          nodeId: "n-1",
          nodeName: "RouteByScore",
          nodeType: "Task",
          startedAt: "2026-01-01T00:00:00Z",
          completedAt: "2026-01-01T00:00:01Z",
          fact: "Completed",
          conditionRouting
        }
      ],
      edges: [{ from: "n-1", to: "n-2", type: 0 }]
    };

    // Act
    const view = buildExecutionView(execution, graph);

    // Assert
    expect(view.nodes).toHaveLength(1);
    expect(view.nodes[0]?.nodeId).toBe("n-1");
    expect(view.nodes[0]?.nodeType).toBe("Task");
    expect(view.nodes[0]?.conditionRouting).toEqual(conditionRouting);
    expect(view.nodes[0]?.startedAt).toBe("2026-01-01T00:00:00Z");
    expect(view.nodes[0]?.completedAt).toBe("2026-01-01T00:00:01Z");
    expect(view.runtimeEdges).toEqual([{ from: "n-1", to: "n-2", type: 0 }]);
  });

  it("graph の output を ExecutionNodeDTO に引き継ぐ", () => {
    const execution: ExecutionDTO = {
      displayId: "ex-1",
      resourceId: "r-1",
      graphId: "def-1",
      status: "ACTIVE",
      startedAt: "2026-01-01T00:00:00Z",
      cancelRequested: false,
      restartLost: false,
      waiting: false
    };
    const graph: ExecutionGraphDTO = {
      nodes: [
        {
          nodeId: "n-1",
          nodeName: "Task",
          completedAt: "2026-01-01T00:00:02Z",
          fact: "Completed",
          input: { payload: 1 },
          output: { result: 42 },
          attempt: 2,
          workerId: "wk-1",
          waitKey: "resume-key",
          allowedEvents: ["approve", "reject"],
          canceledByExecution: true
        }
      ],
      edges: []
    };

    const view = buildExecutionView(execution, graph);

    expect(view.nodes[0]?.nodeId).toBe("n-1");
    expect(view.nodes[0]?.input).toEqual({ payload: 1 });
    expect(view.nodes[0]?.output).toEqual({ result: 42 });
    expect(view.nodes[0]?.attempt).toBe(2);
    expect(view.nodes[0]?.workerId).toBe("wk-1");
    expect(view.nodes[0]?.waitKey).toBe("resume-key");
    expect(view.nodes[0]?.allowedEvents).toEqual(["approve", "reject"]);
    expect(view.nodes[0]?.canceledByExecution).toBe(true);
  });

  it("未完了の Wait ノードは WAITING にする", () => {
    // Arrange
    const execution: ExecutionDTO = {
      displayId: "ex-1",
      resourceId: "r-1",
      graphId: "def-1",
      status: "ACTIVE",
      startedAt: "2026-01-01T00:00:00Z",
      cancelRequested: false,
      restartLost: false,
      waiting: false
    };
    const graph: ExecutionGraphDTO = {
      nodes: [
        {
          nodeId: "wait-1",
          nodeName: "flow.approve.wait",
          nodeType: "Wait",
          startedAt: "2026-01-01T00:00:00Z",
          completedAt: null,
          allowedEvents: ["approve", "reject"]
        }
      ],
      edges: []
    };

    // Act
    const view = buildExecutionView(execution, graph);

    // Assert
    expect(view.nodes[0]?.status).toBe("WAITING");
    expect(view.nodes[0]?.allowedEvents).toEqual(["approve", "reject"]);
  });

  it("graph の failure をコードと文字列の引数だけ引き継ぎ、形の崩れた failure は捨てる", () => {
    // Arrange
    const execution: ExecutionDTO = {
      displayId: "ex-1",
      resourceId: "r-1",
      graphId: "def-1",
      status: "FAILED",
      startedAt: "2026-01-01T00:00:00Z",
      cancelRequested: false,
      restartLost: false,
      waiting: false
    };
    const graph: ExecutionGraphDTO = {
      nodes: [
        {
          nodeId: "n-1",
          nodeName: "Query",
          nodeType: "Task",
          startedAt: "2026-01-01T00:00:00Z",
          completedAt: "2026-01-01T00:00:01Z",
          fact: "Failed",
          failure: { code: "action.binding.unavailable", arguments: { slot: "pageSize", count: 3 } }
        },
        {
          nodeId: "n-2",
          nodeName: "Other",
          nodeType: "Task",
          startedAt: "2026-01-01T00:00:00Z",
          completedAt: "2026-01-01T00:00:01Z",
          fact: "Failed",
          failure: { code: 42 }
        }
      ],
      edges: []
    };

    // Act
    const view = buildExecutionView(execution, graph);

    // Assert
    expect(view.nodes[0]?.failure).toEqual({ code: "action.binding.unavailable", arguments: { slot: "pageSize" } });
    expect(view.nodes[1]?.failure).toBeUndefined();
  });
});
