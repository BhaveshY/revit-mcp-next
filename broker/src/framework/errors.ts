// ErrorCatalog rendering (SPEC §4.3, §5.6): the fix: line and the numbered options come from the catalog templates,
// never from add-in free text. Frozen in wave 2.

import { byName, ERRORS, fullProperties } from "@revit-mcp-next/contracts/catalog";
import { canonicalErrorCode, type FixTemplate } from "@revit-mcp-next/contracts/errors";
import { canonValue, editDistance } from "./normalize.js";

export interface FixContext {
  code: string;
  tool: string;
  op: string | null;
  key: string;
  /** Effective args of the failing call (confirm/page calls: the stored args). */
  args: Record<string, unknown>;
  details: Record<string, unknown> | null | undefined;
  doc: { n?: number | null; title?: string | null; year?: number | null } | null | undefined;
  /** Tools listed in the active profile (compact/core): unlisted targets are wrapped in read_many/change_set. */
  listedNames?: ReadonlySet<string>;
}

export interface RenderedFix {
  fix: string;
  options?: string[];
}

const PLACEHOLDER = /\$\{([A-Za-z0-9_.]+)\}/g;
const EXACT = /^\$\{([A-Za-z0-9_.]+)\}$/;
const MAX_CALL_CHARS = 1_500;

class Unresolved extends Error {}

function rootValue(ctx: FixContext, root: string): unknown {
  switch (root) {
    case "details":
      return ctx.details ?? {};
    case "args":
      return ctx.args;
    case "doc":
      return ctx.doc ? { n: ctx.doc.n ? `#${ctx.doc.n}` : undefined, title: ctx.doc.title ?? undefined, year: ctx.doc.year ?? undefined } : {};
    case "tool":
      return ctx.tool;
    case "op":
      return ctx.op ?? undefined;
    case "key":
      return ctx.key;
    default:
      return undefined;
  }
}

export function lookup(ctx: FixContext, path: string): unknown {
  const [root, ...rest] = path.split(".");
  let value = rootValue(ctx, root!);
  for (const part of rest) {
    if (value === null || value === undefined) return undefined;
    if (Array.isArray(value) && /^\d+$/.test(part)) value = value[Number(part)];
    else if (typeof value === "object") value = (value as Record<string, unknown>)[part];
    else return undefined;
  }
  // options/candidates entries may be {value,label}: use the value.
  if (value && typeof value === "object" && !Array.isArray(value) && "value" in (value as Record<string, unknown>) && rest.length > 0 && /^\d+$/.test(rest[rest.length - 1]!))
    return (value as Record<string, unknown>).value;
  return value;
}

function interpolateString(text: string, ctx: FixContext): string {
  return text.replace(PLACEHOLDER, (_, path: string) => {
    const v = lookup(ctx, path);
    if (v === undefined || v === null || v === "") throw new Unresolved(path);
    return typeof v === "string" ? v : Array.isArray(v) ? v.map((x) => (typeof x === "object" ? JSON.stringify(x) : String(x))).join(", ") : typeof v === "object" ? JSON.stringify(v) : String(v);
  });
}

/** Deep template application: exact placeholders keep their type (undefined → key dropped). */
function interpolateValue(value: unknown, ctx: FixContext): unknown {
  if (typeof value === "string") {
    const exact = EXACT.exec(value);
    if (exact) return lookup(ctx, exact[1]!);
    return interpolateString(value, ctx);
  }
  if (Array.isArray(value)) return value.map((v) => interpolateValue(v, ctx)).filter((v) => v !== undefined);
  if (value && typeof value === "object") {
    const out: Record<string, unknown> = {};
    for (const [k, v] of Object.entries(value as Record<string, unknown>)) {
      const key = EXACT.test(k) || k.includes("${") ? interpolateString(k, ctx) : k;
      const resolved = interpolateValue(v, ctx);
      if (resolved !== undefined) out[key] = resolved;
    }
    return out;
  }
  return value;
}

function conditionHolds(template: FixTemplate, ctx: FixContext): boolean {
  if (!template.when) return true;
  const v = lookup(ctx, template.when.path);
  if (template.when.equals === undefined) return v !== undefined && v !== null && v !== "" && !(Array.isArray(v) && v.length === 0);
  if (typeof v === "string" && typeof template.when.equals === "string") return v.toLowerCase() === template.when.equals.toLowerCase();
  return v === template.when.equals;
}

/** `<tool> <json>` with the discriminator first; long arg sets are summarized. */
export function formatCall(tool: string, args: Record<string, unknown>, discriminator?: string | null): string {
  const ordered = discriminator && discriminator in args ? { [discriminator]: args[discriminator], ...Object.fromEntries(Object.entries(args).filter(([k]) => k !== discriminator)) } : args;
  return `${tool} ${JSON.stringify(ordered)}`;
}

function discriminatorOf(tool: string): string | null {
  return byName.get(tool)?.discriminator ?? null;
}

function toolEnumFor(tool: string, param: string): string[] {
  const items = byName.get(tool)?.properties[param]?.items as { properties?: Record<string, { enum?: string[] }> } | undefined;
  return items?.properties?.tool?.enum ?? [];
}

/**
 * Format a call to `tool`, wrapping it in read_many or change_set when `listedNames` is set and `tool` is not listed
 * in the active profile. Returns null when the tool is neither listed nor wrappable in this profile.
 */
function formatForProfile(tool: string, args: Record<string, unknown>, listedNames?: ReadonlySet<string>): string | null {
  if (!listedNames || listedNames.has(tool)) return formatCall(tool, args, discriminatorOf(tool));
  const spec = byName.get(tool);
  if (!spec) return null;
  const op = spec.discriminator ? String(args[spec.discriminator] ?? spec.defaultOp ?? "") : "";
  const opSpec = spec.ops[op];
  if (!opSpec) return null;
  if (listedNames.has("read_many") && opSpec.meta.kind === "read" && toolEnumFor("read_many", "calls").includes(tool)) {
    return formatCall("read_many", { calls: [{ tool, args }] });
  }
  if (listedNames.has("change_set") && opSpec.meta.cs && toolEnumFor("change_set", "ops").includes(tool)) {
    const rest = Object.fromEntries(Object.entries(args).filter(([k]) => k !== spec.discriminator));
    return formatCall("change_set", { ops: [{ tool, ...(op ? { op } : {}), ...rest }] });
  }
  return null;
}

function renderTemplate(template: FixTemplate, ctx: FixContext): RenderedFix | null {
  try {
    if (!conditionHolds(template, ctx)) return null;
    const note = template.note ? ` (${interpolateString(template.note, ctx)})` : "";
    switch (template.kind) {
      case "call": {
        const tool = interpolateString(template.tool, ctx);
        const args = typeof template.args === "string" ? interpolateValue(template.args, ctx) : interpolateValue(template.args, ctx);
        if (!args || typeof args !== "object" || Array.isArray(args)) return null;
        const call = formatForProfile(tool, args as Record<string, unknown>, ctx.listedNames);
        if (!call) return null;
        return { fix: `${call}${note}` };
      }
      case "same_call_with": {
        const set = interpolateValue(template.set, ctx) as Record<string, unknown>;
        // A nested or indexed param ("values.Fire Ratng", "ops[2].type", "sheets[1]") is not a top-level arg: let the
        // next template of the chain (ask/help) render instead of a call with a bogus key.
        if (Object.keys(set).some((k) => /[.[]/.test(k))) return null;
        // A param the tool does not have (an op's param inside change_set, e.g. "number") is not a top-level arg either.
        const spec = byName.get(ctx.tool);
        if (spec) {
          const props = fullProperties(spec);
          if (Object.keys(set).some((k) => !(k in props))) return null;
        }
        const call = formatForProfile(ctx.tool, { ...ctx.args, ...set }, ctx.listedNames);
        if (!call) return null;
        if (call.length > MAX_CALL_CHARS) return { fix: `repeat the same ${ctx.tool} call${Object.keys(set).length ? ` with ${JSON.stringify(set)}` : ""}${note}` };
        return { fix: `${call}${note}` };
      }
      case "same_call_without": {
        const args = { ...ctx.args };
        for (const k of template.drop) delete args[k];
        const call = formatForProfile(ctx.tool, args, ctx.listedNames);
        if (!call) return null;
        if (call.length > MAX_CALL_CHARS) return { fix: `repeat the same ${ctx.tool} call without ${template.drop.join(", ")}${note}` };
        return { fix: `${call}${note}` };
      }
      case "choose": {
        const options = optionList(ctx.details);
        if (options.length === 0) return null;
        const base = template.base ? (interpolateValue(template.base, ctx) as Record<string, unknown>) : template.tool === ctx.tool ? { ...ctx.args } : {};
        const call = formatForProfile(template.tool, { ...base, [template.arg]: options[0]!.value }, ctx.listedNames);
        if (!call) return null;
        return { fix: `${call}${options.length > 1 ? " (or another option)" : ""}${note}`, options: options.map((o, i) => `${i + 1}) ${o.label}`) };
      }
      case "ask":
        return { fix: `ask the user: ${interpolateString(template.text, ctx)}${note}` };
      case "retry_in":
        return { fix: `retry in ${template.seconds} s${note}` };
    }
  } catch (error) {
    if (error instanceof Unresolved) return null;
    throw error;
  }
  return null;
}

export interface OptionItem {
  value: unknown;
  label: string;
}

/** details.options (or candidates/buttons) as {value,label}. */
export function optionList(details: Record<string, unknown> | null | undefined): OptionItem[] {
  if (!details) return [];
  const raw = (details.options ?? details.candidates ?? details.buttons) as unknown;
  if (!Array.isArray(raw)) return [];
  return raw
    .map((o): OptionItem | null => {
      if (o === null || o === undefined) return null;
      if (typeof o === "string" || typeof o === "number") return { value: o, label: String(o) };
      if (typeof o === "object") {
        const r = o as Record<string, unknown>;
        const value = r.value ?? r.name ?? r.id ?? r.title;
        if (value === undefined) return null;
        return { value, label: String(r.label ?? r.name ?? value) };
      }
      return null;
    })
    .filter((o): o is OptionItem => o !== null);
}

function firstRenderable(templates: FixTemplate | FixTemplate[] | undefined, ctx: FixContext): RenderedFix | null {
  if (!templates) return null;
  for (const t of Array.isArray(templates) ? templates : [templates]) {
    const r = renderTemplate(t, ctx);
    if (r) return r;
  }
  return null;
}

// ------------------------------------------------------------------------------------------------ enrichment

const FAILURE_CAUSES: Array<[RegExp, string]> = [
  [/too short|short (curve|line|segment)|curve length|shortcurvetolerance|too small|tiny|degenerate|zero[- ]length|coincident points/i, "short_segment"],
  [/self[- ]?intersect|intersects itself|crosses itself|overlapping (lines|curves)|not (a )?closed|open loop|loop is open|discontinu|curve loop|lines? (are|is) not continuous|must form a closed/i, "bad_loop"],
  [/already (placed )?(on|in) (a|another|the) sheet|already placed on|already has a viewport|cannot be added to the sheet|can't be placed on (the|a) sheet|already on sheet/i, "on_sheet"],
  [/view template|controlled by (the |a )?template|template controls/i, "template"],
];

function failureText(details: Record<string, unknown>): string {
  const parts: string[] = [];
  for (const k of ["apiMessage", "message", "reason", "hint"]) if (typeof details[k] === "string") parts.push(details[k] as string);
  const failures = details.failures;
  if (Array.isArray(failures)) for (const f of failures) parts.push(typeof f === "string" ? f : f && typeof f === "object" ? String((f as Record<string, unknown>).text ?? (f as Record<string, unknown>).message ?? "") : "");
  return parts.join(" | ");
}

/** Largest span of the call's unit-less lengths (points, start/end, height) in the call's numbers; null when none. */
export function lengthSpan(args: Record<string, unknown>): number | null {
  const xs: number[] = [];
  const ys: number[] = [];
  const visit = (v: unknown) => {
    if (Array.isArray(v) && v.length >= 2 && v.length <= 3 && v.every((n) => typeof n === "number")) {
      xs.push(v[0] as number);
      ys.push(v[1] as number);
    } else if (Array.isArray(v)) for (const item of v) visit(item);
  };
  for (const k of ["points", "start", "end", "loops", "boundary", "profile", "path"]) if (args[k] !== undefined) visit(args[k]);
  if (xs.length >= 2) return Math.max(Math.max(...xs) - Math.min(...xs), Math.max(...ys) - Math.min(...ys));
  return null;
}

/** True when a call without units has lengths that look like meters (a span under 50 "mm"). */
export function looksLikeMeters(args: Record<string, unknown>): boolean {
  if (args.units !== undefined) return false;
  const span = lengthSpan(args);
  return span !== null && span > 0 && span < 50;
}

/**
 * Structured hints derived from what the call and the error already carry, so the catalog templates can render a
 * concrete fix: Revit failure causes, a corrected values key for a misspelled parameter.
 */
function enrich(ctx: FixContext, code: string): FixContext {
  const details = ctx.details ?? {};
  if (code === "REVIT_TRANSACTION_ROLLED_BACK" || code === "REVIT_REFUSED") {
    const text = failureText(details);
    const hit = FAILURE_CAUSES.find(([re]) => re.test(text));
    if (!hit || details.cause !== undefined) return ctx;
    const extra: Record<string, unknown> = { cause: hit[1] };
    if (hit[1] === "short_segment" && looksLikeMeters(ctx.args) && byName.get(ctx.tool) && "units" in fullProperties(byName.get(ctx.tool)!)) extra.units_suspect = "yes";
    if (hit[1] === "template" && details.view === undefined && typeof ctx.args.view === "string") extra.view = ctx.args.view;
    return { ...ctx, details: { ...details, ...extra } };
  }
  if (code === "NOT_FOUND" && details.kind === "parameter" && details.alternative === undefined) {
    const closest = Array.isArray(details.closest) ? details.closest : [];
    const wrong = typeof details.value === "string" ? details.value : null;
    const best = typeof closest[0] === "string" ? closest[0] : null;
    if (!wrong || !best || wrong === best || !isPlausibleTypo(wrong, best)) return ctx;
    const rename = (values: unknown): unknown => {
      if (!values || typeof values !== "object" || Array.isArray(values) || !(wrong in (values as Record<string, unknown>))) return values;
      return Object.fromEntries(Object.entries(values as Record<string, unknown>).map(([k, v]) => [k === wrong ? best : k, v]));
    };
    let args: Record<string, unknown> | null = null;
    if (ctx.args.values && typeof ctx.args.values === "object" && wrong in (ctx.args.values as Record<string, unknown>)) args = { ...ctx.args, values: rename(ctx.args.values) };
    else if (Array.isArray(ctx.args.rows) && ctx.args.rows.some((r) => r && typeof r === "object" && wrong in (((r as Record<string, unknown>).values ?? {}) as Record<string, unknown>)))
      args = { ...ctx.args, rows: ctx.args.rows.map((r) => (r && typeof r === "object" ? { ...(r as Record<string, unknown>), values: rename((r as Record<string, unknown>).values) } : r)) };
    if (!args || JSON.stringify(args).length > 1_200) return ctx;
    return { ...ctx, details: { ...details, alternative: { tool: ctx.tool, args } } };
  }
  return ctx;
}

/** True only when `candidate` is genuinely close to `wrong` (avoids rewriting an unrelated param name blindly). */
function isPlausibleTypo(wrong: string, candidate: string): boolean {
  const a = canonValue(wrong);
  const b = canonValue(candidate.replace(/\s*\[[^\]]+\]\s*$/, ""));
  if (!a || !b) return false;
  if (a === b) return true;
  const shorter = Math.min(a.length, b.length);
  const longer = Math.max(a.length, b.length);
  if (shorter >= 4 && shorter / longer >= 0.7 && (b.includes(a) || a.includes(b))) return true;
  const maxDist = longer >= 8 ? 3 : longer >= 5 ? 2 : 1;
  return editDistance(a, b) <= maxDist;
}

/** Render the fix line (and options) for an error code. */
export function renderFix(input: FixContext): RenderedFix {
  const code = canonicalErrorCode(input.code);
  const ctx = enrich(input, code);
  const spec = ERRORS[code];
  if (!spec) return { fix: formatCall("help", { topic: code }) };
  const main = firstRenderable(spec.fix, { ...ctx, code }) ?? { fix: formatCall("help", { topic: code }) };
  const alt = firstRenderable(spec.or, { ...ctx, code });
  const options = main.options ?? (optionList(ctx.details).length > 0 && ["AMBIGUOUS_NAME", "NOT_FOUND", "TARGET_AMBIGUOUS", "TARGET_CLOSED", "DOC_NOT_OPEN", "PROJECT_DOC_REQUIRED", "FAMILY_DOC_REQUIRED", "BUTTON_NOT_FOUND"].includes(code)
    ? optionList(ctx.details).map((o, i) => `${i + 1}) ${o.label}`)
    : undefined);
  return { fix: alt && alt.fix !== main.fix ? `${main.fix}, or ${alt.fix}` : main.fix, options };
}

export function errorMeaning(code: string): string | undefined {
  return ERRORS[canonicalErrorCode(code)]?.meaning;
}

export function nothingChanged(code: string): boolean | undefined {
  return ERRORS[canonicalErrorCode(code)]?.nothingChanged;
}
