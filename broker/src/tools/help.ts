// help: {} (instructions + index), {tool} (ops with params and an example), {tool, op} (full params, registry facts,
// examples), {topic} (topics and error/warning/notice codes). A topic or tool that is not an exact name searches
// tools, ops and BIM words ("place a door", "hide walls"; search/query are accepted as topic). Generated from the
// catalog; no Revit needed.
import { byName, CATALOG } from "@revit-mcp-next/contracts/catalog";
import { closestTool, helpIndex, helpOp, helpTool, helpTopic } from "../framework/help.js";
import { searchOps } from "../framework/intent.js";
import { closest } from "../framework/normalize.js";
import { formatCall } from "../framework/errors.js";
import type { ToolContext, ToolModule, ToolOutcome } from "../framework/types.js";
import type { ToolSpec } from "@revit-mcp-next/contracts/catalog";

async function handle(ctx: ToolContext): Promise<ToolOutcome> {
  const tool = typeof ctx.args.tool === "string" ? ctx.args.tool.trim() : "";
  const op = typeof ctx.args.op === "string" ? ctx.args.op.trim() : "";
  const topic = typeof ctx.args.topic === "string" ? ctx.args.topic.trim() : "";
  const listed = ctx.services.tools.listed();
  // A trimmed profile (compact, core) still runs every other tool through read_many/change_set: search all of them.
  const callable = CATALOG.filter((t) => ctx.services.tools.isCallable(t.name));
  const listedNames = new Set(listed.map((t) => t.name));
  if (!tool && !topic) {
    if (op) return ctx.fail("INVALID_ARGS", "help op needs tool", { param: "tool", reason: "missing", example: { tool: "create_elements", op } });
    return helpIndex(listed);
  }
  if (tool) {
    const name = tool.replace(/^mcp__revit__/, "");
    const spec = byName.get(name);
    if (!spec) {
      const found = search(tool, callable, listedNames);
      if (found) return found;
      const near = closestTool(name);
      return ctx.fail("NOT_FOUND", `there is no tool "${tool}"`, { param: "tool", kind: "tool", value: tool, candidates: near ? [near] : CATALOG.map((t) => t.name).slice(0, 8) });
    }
    if (!op) return viaWrapper(helpTool(spec), spec, null, listedNames);
    if (!spec.discriminator) return viaWrapper(helpOp(spec, ""), spec, "", listedNames);
    if (!(op in spec.ops)) {
      const near = closest(op, Object.keys(spec.ops));
      return ctx.fail("NOT_FOUND", `${spec.name} has no ${spec.discriminator} "${op}"`, { param: "op", kind: spec.discriminator, value: op, candidates: near ? [near.option] : Object.keys(spec.ops) });
    }
    return viaWrapper(helpOp(spec, op), spec, op, listedNames);
  }
  const found = helpTopic(topic) ?? search(topic, callable, listedNames);
  if (found) return found;
  return ctx.fail("NOT_FOUND", `there is no help topic "${topic}"`, { param: "topic", kind: "topic", value: topic, candidates: ["targeting", "confirm", "units", "selectors", "paging", "jobs", "images", "errors"] });
}

/**
 * The call that runs an op of a tool this profile does not list: read_many for reads, change_set for change-set writes.
 * Null when the tool is listed, or when the op cannot be wrapped (lifecycle ops outside a wrapper).
 */
export function wrappedCall(spec: ToolSpec, op: string, example: Record<string, unknown> | undefined, listedNames: ReadonlySet<string>): string | null {
  if (listedNames.has(spec.name)) return null;
  const opSpec = spec.ops[op];
  if (!opSpec) return null;
  const args = example ?? (spec.discriminator ? { [spec.discriminator]: op } : {});
  const readTools = toolEnum("read_many", "calls");
  if (listedNames.has("read_many") && opSpec.meta.kind === "read" && readTools.includes(spec.name)) {
    return formatCall("read_many", { calls: [{ tool: spec.name, args }] });
  }
  const writeTools = toolEnum("change_set", "ops");
  if (listedNames.has("change_set") && opSpec.meta.cs && writeTools.includes(spec.name)) {
    const rest = Object.fromEntries(Object.entries(args).filter(([k]) => k !== "op"));
    return formatCall("change_set", { ops: [{ tool: spec.name, op, ...rest }] });
  }
  return null;
}

function toolEnum(tool: string, param: string): string[] {
  const items = byName.get(tool)?.properties[param]?.items as { properties?: Record<string, { enum?: string[] }> } | undefined;
  return items?.properties?.tool?.enum ?? [];
}

/** help {tool[,op]} on a tool this profile does not list: next names the wrapper call that runs it. */
function viaWrapper(outcome: ToolOutcome, spec: ToolSpec, op: string | null, listedNames: ReadonlySet<string>): ToolOutcome {
  if (listedNames.has(spec.name)) return outcome;
  const name = op ?? Object.keys(spec.ops)[0] ?? "";
  const call = wrappedCall(spec, name, spec.ops[name]?.examples[0], listedNames);
  const note = call
    ? `${spec.name} is not listed in this profile; run it through ${call.startsWith("read_many") ? "read_many" : "change_set"}`
    : `${spec.name}${op ? ` ${op}` : ""} is not reachable in this profile; ask the user to start the server with REVIT_MCP_NEXT_PROFILE=full`;
  return { ...outcome, summary: `${outcome.summary ?? ""} (${note})`.trim(), ...(call ? { next: call } : {}) };
}

/** Search answer: the best matching ops with a copy-pasteable example each; null when nothing matches. */
function search(query: string, tools: ToolSpec[], listedNames: ReadonlySet<string>): ToolOutcome | null {
  const hits = searchOps(query, tools, 5);
  if (hits.length === 0) return null;
  const matches = hits.map((h) => {
    const spec = byName.get(h.tool)!;
    const direct = listedNames.has(h.tool);
    const wrapped = direct ? null : wrappedCall(spec, h.op, h.example, listedNames);
    return {
      tool: h.tool,
      ...(spec.discriminator ? { [spec.discriminator]: h.op } : {}),
      ...(direct && h.example ? { example: formatCall(h.tool, h.example, spec.discriminator) } : {}),
      ...(wrapped ? { example: wrapped, via: wrapped.startsWith("read_many") ? "read_many" : "change_set" } : {}),
      ...(!direct && !wrapped ? { note: "not reachable in this profile" } : {}),
      help: formatCall("help", spec.discriminator ? { tool: h.tool, op: h.op } : { tool: h.tool }),
    };
  });
  const top = hits[0]!;
  const topSpec = byName.get(top.tool)!;
  return {
    status: "ok",
    summary: `help search "${query}": best match ${top.tool}${topSpec.discriminator ? ` ${topSpec.discriminator}=${top.op}` : ""}`,
    data: { search: query, matches },
    next: formatCall("help", topSpec.discriminator ? { tool: top.tool, op: top.op } : { tool: top.tool }),
    doc: null,
    raw: true,
  };
}

export const module: ToolModule = { name: "help", handle };
