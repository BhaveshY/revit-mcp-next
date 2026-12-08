// Signature-derived validation (SPEC §5.3 steps 8-9).
//  - The discriminator: missing → the tool's defaultOp or INVALID_ARGS listing the ops; unknown → UNKNOWN_OP with the closest.
//  - req groups: ',' separates groups; '/' = exactly one alternative; '+' = together; "ids/from/filter" is the sel group.
//    A param listed in an alternative and in opt (place_family host, along) may also accompany another alternative.
//  - A missing requirement gives INVALID_ARGS whose example is the op's example filled with the user's values.
//  - Params not used by the op give warn PARAM_IGNORED and are dropped.
// Frozen in wave 2.

import { byName, fullProperties, type ToolSpec } from "@revit-mcp-next/contracts/catalog";
import { TAIL_PARAMS } from "@revit-mcp-next/contracts/catalog/params";
import { buildAlternative, crossToolTargets, sameToolSynonym } from "./intent.js";
import { canonValue, closest, type ArgError } from "./normalize.js";

export interface OpResolution {
  op: string | null;
  error?: { code: "INVALID_ARGS" | "UNKNOWN_OP"; message: string; details: Record<string, unknown> };
}

/**
 * Determine the op from the discriminator (after normalization). `raw` = the caller's args before normalization: an op
 * that belongs to another tool is answered with a validated call to that tool built from them (details.alternative).
 */
export function resolveOp(spec: ToolSpec, args: Record<string, unknown>, prefix = "", raw?: Record<string, unknown>): OpResolution {
  if (!spec.discriminator) return { op: null };
  const disc = spec.discriminator;
  const ops = Object.keys(spec.ops);
  const value = args[disc];
  if (value === undefined || value === null || value === "") {
    if (spec.defaultOp) {
      args[disc] = spec.defaultOp;
      return { op: spec.defaultOp };
    }
    // Fingerprint: the op whose params cover most of the caller's keys gives the example, filled with their values.
    const best = inferOp(spec, args);
    const example = best ? exampleFor(spec, best, args) : spec.ops[ops[0]!]?.examples[0];
    return {
      op: null,
      error: {
        code: "INVALID_ARGS",
        message: `${prefix}${spec.name} needs ${disc}: one of ${ops.join(", ")}${best ? `; your params fit ${disc}=${best}` : ""}`,
        details: { param: disc, reason: "missing", values: ops, example },
      },
    };
  }
  const name = String(value);
  if (name in spec.ops) return { op: name };
  const hit = ops.find((o) => canonValue(o) === canonValue(name));
  if (hit) {
    args[disc] = hit;
    return { op: hit };
  }
  const near = closest(name, ops);
  // A one-letter slip stays on this tool; a word of another tool ("door" on create_elements) goes there.
  if (!near || near.distance > 1) {
    const synonym = sameToolSynonym(spec.name, name);
    if (synonym) {
      const alternative = buildAlternative({ tool: spec.name, op: synonym }, raw ?? args, checkCall, fillExample);
      return {
        op: null,
        error: {
          code: "UNKNOWN_OP",
          message: `${prefix}${spec.name} has no ${disc} "${name}"; use ${disc}=${synonym}`,
          details: { param: disc, value: name, ops, closest: synonym, ...(alternative ? { alternative } : {}) },
        },
      };
    }
    const source = raw ?? args;
    for (const target of crossToolTargets(spec.name, name)) {
      const alternative = buildAlternative(target, source, checkCall, fillExample);
      if (!alternative) continue;
      const what = target.op ? `${target.tool} ${byNameDisc(target.tool)}=${target.op}` : target.tool;
      return {
        op: null,
        error: {
          code: "UNKNOWN_OP",
          message: `${prefix}${spec.name} has no ${disc} "${name}"; that is done with ${what}`,
          details: { param: disc, value: name, ops, alternative },
        },
      };
    }
  }
  return {
    op: null,
    error: {
      code: "UNKNOWN_OP",
      message: `${prefix}${spec.name} has no ${disc} "${name}"${near ? `; closest: ${near.option}` : ""}`,
      details: { param: disc, value: name, ops, closest: near?.option },
    },
  };
}

function byNameDisc(tool: string): string {
  return byName.get(tool)?.discriminator ?? "op";
}

/** Normalize + resolve + validate a call built by the broker (alternatives must validate before they are offered). */
function checkCall(spec: ToolSpec, args: Record<string, unknown>): { args: Record<string, unknown>; ok: boolean } {
  const r = resolveOp(spec, args);
  if (r.error) return { args, ok: false };
  const v = validateOp(spec, r.op, args);
  return { args: v.args, ok: !v.error && v.warnings.length === 0 };
}

/** The op whose req+opt params cover most of the caller's keys (ties: catalog order); null when nothing fits. */
export function inferOp(spec: ToolSpec, args: Record<string, unknown>): string | null {
  const keys = Object.keys(args).filter((k) => k !== spec.discriminator && !(TAIL_PARAMS as readonly string[]).includes(k));
  if (keys.length === 0) return null;
  let best: string | null = null;
  let bestScore = 0;
  let bestMissing = Infinity;
  for (const [op, o] of Object.entries(spec.ops)) {
    const own = new Set([...paramList(o.req), ...paramList(o.opt), ...paramList(o.moreOpt ?? "")]);
    const score = keys.filter((k) => own.has(k)).length;
    // Fewer unmet required groups breaks ties (a wall's level+points over a floor's level+points is still catalog order).
    const missing = parseGroups(o.req).filter((g) => !g.some((alt) => alt.every((p) => keys.includes(p)))).length;
    if (score > bestScore || (score === bestScore && score > 0 && missing < bestMissing)) {
      best = op;
      bestScore = score;
      bestMissing = missing;
    }
  }
  return best;
}

/** The op's example with the caller's params that op uses filled in. */
function exampleFor(spec: ToolSpec, op: string, args: Record<string, unknown>): Record<string, unknown> | undefined {
  const o = spec.ops[op]!;
  const own = new Set([...paramList(o.req), ...paramList(o.opt), ...paramList(o.moreOpt ?? "")]);
  const usable = Object.fromEntries(Object.entries(args).filter(([k]) => own.has(k)));
  return fillExample(spec, op, usable) ?? o.examples[0];
}

type Group = string[][];

export function parseGroups(req: string): Group[] {
  if (!req.trim()) return [];
  return req.split(",").map((g) => g.split("/").map((alt) => alt.split("+").map((p) => p.trim()).filter(Boolean)));
}

function paramList(sig: string): string[] {
  return sig.split(/[,/+]/).map((p) => p.trim()).filter(Boolean);
}

/** "level, points (or start+end)" */
export function describeGroup(group: Group): string {
  if (group.length === 1) return group[0]!.join(" and ");
  if (group.length === 3 && group.every((a) => a.length === 1) && group.map((a) => a[0]).join("/") === "ids/from/filter") return "one of ids, from or filter";
  return group.map((alt, i) => (i === 0 ? alt.join("+") : `or ${alt.join("+")}`)).join(" ");
}

export interface ValidateOptions {
  /** Confirm and page calls replay stored args: skip requirement checks. */
  skipRequired?: boolean;
  prefix?: string;
}

export interface ValidateResult {
  args: Record<string, unknown>;
  warnings: string[];
  error?: ArgError;
}

const isPresent = (args: Record<string, unknown>, p: string) => args[p] !== undefined && args[p] !== null && !(Array.isArray(args[p]) && (args[p] as unknown[]).length === 0);

/** Per-op validation from the req/opt signature. */
export function validateOp(spec: ToolSpec, op: string | null, args: Record<string, unknown>, options: ValidateOptions = {}): ValidateResult {
  const warnings: string[] = [];
  const prefix = options.prefix ?? "";
  const opSpec = spec.ops[op ?? ""];
  if (!opSpec) return { args, warnings, error: { code: "INVALID_ARGS", message: `${prefix}${spec.name}: unknown op`, details: { reason: "unknown op" } } };
  const props = fullProperties(spec);
  const allowed = new Set<string>([...paramList(opSpec.req), ...paramList(opSpec.opt), ...paramList(opSpec.moreOpt ?? "")]);
  for (const t of TAIL_PARAMS) if (t in props) allowed.add(t);
  if (spec.discriminator) allowed.add(spec.discriminator);
  const out: Record<string, unknown> = {};
  const label = op ? `${spec.name} ${spec.discriminator}=${op}` : spec.name;
  for (const [k, v] of Object.entries(args)) {
    if (allowed.has(k)) out[k] = v;
    else warnings.push(`PARAM_IGNORED ${prefix}${k} is not used by ${label}`);
  }
  if (options.skipRequired) return { args: out, warnings };

  const groups = parseGroups(opSpec.req);
  const emptyOk = new Set(paramList(opSpec.emptyOk ?? ""));
  const present = (o: Record<string, unknown>, p: string) => emptyOk.has(p) ? Array.isArray(o[p]) || isPresent(o, p) : isPresent(o, p);
  // A param that is also optional for the op (place: host with at, along with room) may accompany another alternative.
  const optional = new Set([...paramList(opSpec.opt), ...paramList(opSpec.moreOpt ?? "")]);
  const problems: string[] = [];
  let firstParam: string | undefined;
  for (const group of groups) {
    const complete = group.filter((alt) => alt.every((p) => present(out, p)));
    if (complete.length === 1) {
      const chosen = new Set(complete[0]);
      const extra = group.flat().filter((p) => !chosen.has(p) && !optional.has(p) && present(out, p));
      if (extra.length > 0) {
        problems.push(`use ${describeGroup(group)}, not both (${[...chosen].join("+")} and ${extra.join(", ")})`);
        firstParam ??= extra[0];
      }
      continue;
    }
    if (complete.length > 1) {
      problems.push(`use only one of ${group.map((a) => a.join("+")).join(", ")}`);
      firstParam ??= complete[1]![0];
      continue;
    }
    const partial = group.find((alt) => alt.some((p) => present(out, p)));
    if (partial) {
      const missing = partial.filter((p) => !present(out, p));
      problems.push(`${partial.join("+")} go together; missing ${missing.join(", ")}`);
      firstParam ??= missing[0];
    } else {
      problems.push(`missing ${describeGroup(group)}`);
      firstParam ??= group[0]![0];
    }
  }
  if (problems.length > 0) {
    const needs = groups.map(describeGroup).join(", ");
    return {
      args: out,
      warnings,
      error: {
        code: "INVALID_ARGS",
        message: `${prefix}${label} needs ${needs}; ${problems.join("; ")}`,
        details: { param: firstParam, reason: problems.join("; "), example: fillExample(spec, op, out) },
      },
    };
  }
  return { args: out, warnings };
}

/** The op's example with the user's own values filled in (the INVALID_ARGS fix). */
export function fillExample(spec: ToolSpec, op: string | null, userArgs: Record<string, unknown>): Record<string, unknown> | undefined {
  const opSpec = spec.ops[op ?? ""];
  if (!opSpec || opSpec.examples.length === 0) return undefined;
  const userKeys = Object.keys(userArgs).filter((k) => k !== "confirm" && k !== "page");
  const best = [...opSpec.examples].sort((a, b) => overlap(b, userKeys) - overlap(a, userKeys))[0]!;
  const filled: Record<string, unknown> = { ...best };
  for (const k of userKeys) filled[k] = userArgs[k];
  // Keep one alternative per group: the user's choice wins over the example's.
  for (const group of parseGroups(opSpec.req)) {
    if (group.length < 2) continue;
    const userAlt = group.find((alt) => alt.some((p) => userKeys.includes(p)));
    if (!userAlt) continue;
    for (const alt of group) if (alt !== userAlt) for (const p of alt) if (!userKeys.includes(p)) delete filled[p];
  }
  // Discriminator first for readability.
  if (spec.discriminator && op) return { [spec.discriminator]: op, ...Object.fromEntries(Object.entries(filled).filter(([k]) => k !== spec.discriminator)) };
  return filled;
}

function overlap(example: Record<string, unknown>, keys: string[]): number {
  return keys.filter((k) => k in example).length;
}
