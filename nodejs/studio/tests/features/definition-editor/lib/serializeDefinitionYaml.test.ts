import { describe, expect, it } from "vitest";
import { serializeDefinitionYaml } from "@/features/definition-editor/lib/serializeDefinitionYaml";
import type { DefinitionGraphDocument } from "@/features/definition-editor/lib/types";

describe("serializeDefinitionYaml", () => {
  it("単一無条件 edge は next に正規化する", () => {
    const document: DefinitionGraphDocument = {
      version: 1,
      workflow: { name: "W", id: "w-1", description: "desc" },
      nodes: [
        { name: "s", type: "start", next: "a" },
        {
          name: "a",
          type: "action",
          action: "noop",
          error: "e",
          edges: [{ to: "e" }]
        },
        { name: "e", type: "end" }
      ]
    };

    const yaml = serializeDefinitionYaml(document);
    expect(yaml).toContain("next: e");
    expect(yaml).not.toContain("edges:");
    expect(yaml).toContain("error: e");
    expect(yaml).toContain("id: w-1");
    expect(yaml).toContain("description: desc");
  });

  it("fork / join mode all / 条件付き edge を出力する", () => {
    const document: DefinitionGraphDocument = {
      version: 1,
      workflow: { name: "W" },
      nodes: [
        { name: "f", type: "fork", branches: ["a", "b"] },
        { name: "j", type: "join", mode: "all", next: "e" },
        {
          name: "w",
          type: "wait",
          event: "evt",
          edges: [
            {
              to: "e",
              when: { path: "$.x", op: "EQ", value: 1 },
              order: 1,
              default: true
            }
          ]
        },
        { name: "e", type: "end" }
      ]
    };

    const yaml = serializeDefinitionYaml(document);
    expect(yaml).toContain("branches:");
    expect(yaml).toContain("mode: all");
    expect(yaml).toContain("when:");
    expect(yaml).toContain("default: true");
  });

  it("複数のノードが同じ input を参照していても、エイリアスを書かない", () => {
    // Arrange
    const input = { orderId: "$.input.id" };
    const document: DefinitionGraphDocument = {
      version: 1,
      workflow: { name: "W" },
      nodes: [
        { name: "a", type: "action", action: "x", input },
        { name: "b", type: "action", action: "x", input }
      ]
    };

    // Act
    const yaml = serializeDefinitionYaml(document);

    // Assert
    expect(yaml).not.toMatch(/[&*]a1/);
    expect(yaml.match(/orderId/g)).toHaveLength(2);
  });

  it("空の input オブジェクトは出力しない", () => {
    const document: DefinitionGraphDocument = {
      version: 1,
      workflow: { name: "W" },
      nodes: [{ name: "a", type: "action", action: "x", input: {} }]
    };

    const yaml = serializeDefinitionYaml(document);
    expect(yaml).not.toContain("input:");
  });
});
