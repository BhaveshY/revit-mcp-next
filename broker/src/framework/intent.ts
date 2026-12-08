// Intent routing for weak models: BIM words ("door", "column", "hide", "set_parameter") → the tool and op that does it.
// Used by resolveOp (an op that belongs to another tool answers UNKNOWN_OP with a copy-pasteable call to that tool)
// and by help (a topic or tool that is not an exact name searches tools, ops and these words).
// Every target is a real catalog tool/op; calls built here are validated before they are offered.

import { byName, CATALOG, fullProperties, type ToolSpec } from "@revit-mcp-next/contracts/catalog";
import { canonValue, normalizeArgs } from "./normalize.js";

export interface IntentTarget {
  tool: string;
  op: string;
  /** Preset args (e.g. kind for edit_views create, category for find_elements). */
  args?: Record<string, unknown>;
}

const T = (tool: string, op = "", args?: Record<string, unknown>): IntentTarget => ({ tool, op, ...(args ? { args } : {}) });

/** canonical word (lowercase, no separators) → targets, best first. */
const INTENTS: Record<string, IntentTarget[]> = {
  // place_family
  door: [T("place_family", "place")],
  window: [T("place_family", "place")],
  furniture: [T("place_family", "place")],
  fixture: [T("place_family", "place")],
  equipment: [T("place_family", "place")],
  casework: [T("place_family", "place")],
  light: [T("place_family", "place")],
  lightingfixture: [T("place_family", "place")],
  plumbingfixture: [T("place_family", "place")],
  component: [T("place_family", "place")],
  instance: [T("place_family", "place")],
  familyinstance: [T("place_family", "place")],
  placefamily: [T("place_family", "place")],
  family: [T("place_family", "place"), T("place_family", "load")],
  loadfamily: [T("place_family", "load")],
  // structure
  column: [T("structure", "column")],
  structuralcolumn: [T("structure", "column")],
  pillar: [T("structure", "column")],
  beam: [T("structure", "beam")],
  framing: [T("structure", "beam")],
  girder: [T("structure", "beam")],
  joist: [T("structure", "beam")],
  brace: [T("structure", "brace")],
  bracing: [T("structure", "brace")],
  foundation: [T("structure", "foundation")],
  footing: [T("structure", "foundation")],
  beamsystem: [T("structure", "beam_system")],
  // mep
  pipe: [T("mep", "pipe")],
  piping: [T("mep", "pipe")],
  duct: [T("mep", "duct")],
  ductwork: [T("mep", "duct")],
  conduit: [T("mep", "conduit")],
  cabletray: [T("mep", "cable_tray")],
  tray: [T("mep", "cable_tray")],
  flexpipe: [T("mep", "flex_pipe")],
  flexduct: [T("mep", "flex_duct")],
  circuit: [T("mep", "circuit")],
  // create_elements
  slab: [T("create_elements", "floor")],
  stair: [T("create_elements", "stairs")],
  staircase: [T("create_elements", "stairs")],
  handrail: [T("create_elements", "railing")],
  guardrail: [T("create_elements", "railing")],
  topography: [T("create_elements", "toposolid")],
  terrain: [T("create_elements", "toposolid")],
  // annotate
  tag: [T("annotate", "tag")],
  label: [T("annotate", "tag")],
  tagall: [T("annotate", "tag_all")],
  text: [T("annotate", "text")],
  textnote: [T("annotate", "text")],
  note: [T("annotate", "text")],
  dimension: [T("annotate", "dimension"), T("annotate", "auto_dimension")],
  dim: [T("annotate", "dimension"), T("annotate", "auto_dimension")],
  dimensions: [T("annotate", "dimension"), T("annotate", "auto_dimension")],
  autodimension: [T("annotate", "auto_dimension")],
  autodim: [T("annotate", "auto_dimension")],
  detailline: [T("annotate", "detail_line")],
  filledregion: [T("annotate", "filled_region")],
  hatch: [T("annotate", "filled_region")],
  cloud: [T("annotate", "revision_cloud")],
  revisioncloud: [T("annotate", "revision_cloud")],
  annotation: [T("annotate", "tag")],
  // sheets
  sheet: [T("edit_sheets", "create")],
  newsheet: [T("edit_sheets", "create")],
  createsheet: [T("edit_sheets", "create")],
  titleblock: [T("edit_sheets", "set_titleblock")],
  viewport: [T("edit_sheets", "place")],
  placeview: [T("edit_sheets", "place")],
  autolayout: [T("edit_sheets", "auto_layout")],
  pack: [T("edit_sheets", "auto_layout")],
  packsheet: [T("edit_sheets", "auto_layout")],
  arrange: [T("edit_sheets", "auto_layout")],
  arrangeviews: [T("edit_sheets", "auto_layout")],
  layout: [T("edit_sheets", "auto_layout")],
  layoutviews: [T("edit_sheets", "auto_layout")],
  layoutsheet: [T("edit_sheets", "auto_layout")],
  revision: [T("edit_sheets", "revision_create")],
  // views
  view: [T("edit_views", "create", { kind: "floor_plan" })],
  createview: [T("edit_views", "create", { kind: "floor_plan" })],
  plan: [T("edit_views", "create", { kind: "floor_plan" })],
  floorplan: [T("edit_views", "create", { kind: "floor_plan" })],
  ceilingplan: [T("edit_views", "create", { kind: "ceiling_plan" })],
  section: [T("edit_views", "create", { kind: "section" })],
  elevation: [T("edit_views", "create", { kind: "elevation" })],
  "3d": [T("edit_views", "create", { kind: "3d" })],
  view3d: [T("edit_views", "create", { kind: "3d" })],
  callout: [T("edit_views", "create", { kind: "callout" })],
  viewtemplate: [T("edit_views", "create_template")],
  scale: [T("edit_views", "set")],
  viewrange: [T("edit_views", "set")],
  // graphics and ui
  hide: [T("view_graphics", "hide")],
  hideelements: [T("view_graphics", "hide")],
  unhide: [T("view_graphics", "unhide")],
  show: [T("view_graphics", "unhide")],
  color: [T("view_graphics", "override")],
  colour: [T("view_graphics", "override")],
  override: [T("view_graphics", "override")],
  highlight: [T("view_graphics", "override")],
  colorby: [T("view_graphics", "color_by")],
  colorcode: [T("view_graphics", "color_by")],
  colourby: [T("view_graphics", "color_by")],
  viewfilter: [T("view_graphics", "filter_create")],
  isolate: [T("ui", "isolate")],
  select: [T("ui", "select")],
  zoom: [T("ui", "zoom_to")],
  zoomto: [T("ui", "zoom_to")],
  // parameters and reads
  setparameter: [T("set_parameters")],
  setparameters: [T("set_parameters")],
  setparam: [T("set_parameters")],
  setparams: [T("set_parameters")],
  setvalue: [T("set_parameters")],
  setvalues: [T("set_parameters")],
  setproperty: [T("set_parameters")],
  setmark: [T("set_parameters")],
  parameter: [T("set_parameters"), T("describe_elements")],
  parameters: [T("set_parameters"), T("describe_elements")],
  param: [T("set_parameters"), T("describe_elements")],
  property: [T("describe_elements"), T("set_parameters")],
  properties: [T("describe_elements"), T("set_parameters")],
  getparameter: [T("describe_elements")],
  getparameters: [T("describe_elements")],
  describe: [T("describe_elements")],
  inspect: [T("describe_elements")],
  info: [T("describe_elements")],
  find: [T("find_elements")],
  search: [T("find_elements")],
  query: [T("find_elements")],
  filter: [T("find_elements")],
  count: [T("find_elements")],
  quantity: [T("get_quantities")],
  quantities: [T("get_quantities")],
  takeoff: [T("get_quantities")],
  area: [T("get_quantities"), T("create_elements", "area")],
  volume: [T("get_quantities")],
  screenshot: [T("capture")],
  image: [T("capture"), T("export", "image")],
  picture: [T("capture")],
  snapshot: [T("capture")],
  look: [T("capture")],
  see: [T("capture")],
  // types, schedules, elements
  duplicatetype: [T("edit_types", "duplicate_type")],
  newtype: [T("edit_types", "duplicate_type")],
  createtype: [T("edit_types", "duplicate_type")],
  renametype: [T("edit_types", "rename_type")],
  material: [T("edit_types", "material_create")],
  layers: [T("edit_types", "set_layers")],
  layer: [T("edit_types", "set_layers")],
  projectparam: [T("edit_types", "add_project_param")],
  projectparameter: [T("edit_types", "add_project_param")],
  sharedparam: [T("edit_types", "add_project_param"), T("edit_family", "add_param")],
  refplane: [T("edit_family", "add_ref_plane")],
  referenceplane: [T("edit_family", "add_ref_plane")],
  extrusion: [T("edit_family", "add_extrusion")],
  extrude: [T("edit_family", "add_extrusion")],
  void: [T("edit_family", "add_extrusion")],
  schedule: [T("edit_schedules", "create")],
  createschedule: [T("edit_schedules", "create")],
  readschedule: [T("read_schedule")],
  changetype: [T("modify_elements", "change_type")],
  swaptype: [T("modify_elements", "change_type")],
  settype: [T("modify_elements", "change_type")],
  delete: [T("modify_elements", "delete")],
  remove: [T("modify_elements", "delete")],
  erase: [T("modify_elements", "delete")],
  move: [T("modify_elements", "move")],
  translate: [T("modify_elements", "move")],
  offset: [T("modify_elements", "offset")],
  trim: [T("modify_elements", "trim_extend")],
  extend: [T("modify_elements", "trim_extend")],
  trimextend: [T("modify_elements", "trim_extend")],
  copyparams: [T("modify_elements", "copy_parameters")],
  copyparameters: [T("modify_elements", "copy_parameters")],
  renumber: [T("modify_elements", "renumber")],
  // documents
  save: [T("manage_document", "save")],
  open: [T("manage_document", "open")],
  purge: [T("manage_document", "purge")],
  sync: [T("worksharing", "sync")],
  warnings: [T("check_model", "warnings")],
  clash: [T("check_model", "clashes")],
  clashes: [T("check_model", "clashes")],
  qa: [T("check_model", "design_qa")],
  designqa: [T("check_model", "design_qa")],
  audit: [T("check_model", "design_qa"), T("check_model", "stats")],
  duplicates: [T("check_model", "design_qa")],
  untagged: [T("check_model", "design_qa"), T("annotate", "tag_all")],
};

/** list kinds that are element categories → find_elements category. */
const CATEGORY_WORDS: Record<string, string> = {
  door: "Doors",
  window: "Windows",
  wall: "Walls",
  floor: "Floors",
  roof: "Roofs",
  ceiling: "Ceilings",
  furniture: "Furniture",
  column: "Structural Columns",
  structuralcolumn: "Structural Columns",
  beam: "Structural Framing",
  framing: "Structural Framing",
  pipe: "Pipes",
  duct: "Ducts",
  stair: "Stairs",
  railing: "Railings",
  casework: "Casework",
  lightingfixture: "Lighting Fixtures",
  plumbingfixture: "Plumbing Fixtures",
  genericmodel: "Generic Models",
  element: "",
};

/** Canonical form of a word for lookups; plural 's'/'es' stripped as a second form. */
function forms(word: string): string[] {
  const c = canonValue(word).replace(/[^a-z0-9]/g, "");
  const out = [c];
  if (c.endsWith("ies") && c.length > 4) out.push(`${c.slice(0, -3)}y`);
  if (c.endsWith("es") && c.length > 3) out.push(c.slice(0, -2));
  if (c.endsWith("s") && c.length > 2) out.push(c.slice(0, -1));
  for (const prefix of ["create", "add", "new", "make", "place", "insert", "draw"]) if (c.startsWith(prefix) && c.length > prefix.length + 2) out.push(...forms(c.slice(prefix.length)));
  return [...new Set(out)];
}

function exists(t: IntentTarget): boolean {
  const spec = byName.get(t.tool);
  return !!spec && t.op in spec.ops;
}

/** Tools that operate directly on model elements (so delete/remove can safely redirect to modify_elements.delete). */
const ELEMENT_TOOLS = new Set(["create_elements", "modify_elements", "place_family", "find_elements", "describe_elements", "set_parameters", "structure", "mep"]);

/** Generic op verbs shared across domains: never jump to an unrelated tool just because it has an op with that name. */
const GENERIC_OPS = new Set([
  "create", "add", "new", "edit", "set", "update", "delete", "remove", "rename", "duplicate", "copy", "move",
  "open", "close", "save", "save_as", "reset", "clear", "list", "get", "read", "place", "load", "unload", "reload",
  "enable", "disable", "inspect", "preview", "execute", "status", "cancel",
]);

/** Targets for an op name a tool does not have, best first, never the same tool. */
export function crossToolTargets(fromTool: string, name: string): IntentTarget[] {
  const out: IntentTarget[] = [];
  const allowDeleteRedirect = ELEMENT_TOOLS.has(fromTool);
  const add = (t: IntentTarget) => {
    if (t.tool === "modify_elements" && t.op === "delete" && !allowDeleteRedirect) return;
    if (t.tool !== fromTool && exists(t) && !out.some((o) => o.tool === t.tool && o.op === t.op)) out.push(t);
  };
  const words = forms(name);
  if (fromTool === "list" || fromTool === "find_elements") {
    for (const w of words) {
      const cat = CATEGORY_WORDS[w];
      if (cat) add(T("find_elements", "", { category: [cat] }));
    }
  }
  for (const w of words) for (const t of INTENTS[w] ?? []) add(t);
  // Domain-specific op names on another tool (e.g. create_elements {op:"auto_layout"} -> edit_sheets auto_layout),
  // never generic verbs like "remove" or "create" that mean different things on every tool.
  for (const spec of CATALOG) {
    if (!spec.discriminator || spec.name === fromTool || spec.name === "run_csharp") continue;
    for (const op of Object.keys(spec.ops)) {
      if (GENERIC_OPS.has(op)) continue;
      if (words.includes(canonValue(op).replace(/[^a-z0-9]/g, ""))) add(T(spec.name, op));
    }
  }
  return out;
}

/** A same-tool op for a BIM word (create_elements {op:"slab"} → floor), or null. */
export function sameToolSynonym(tool: string, name: string): string | null {
  for (const w of forms(name)) for (const t of INTENTS[w] ?? []) if (t.tool === tool && exists(t)) return t.op;
  return null;
}

const PARAM_KEYS = ["parameter", "param", "parameter_name", "param_name", "name", "key", "field"];

/**
 * A validated call to `target` built from the caller's raw args: the caller's params the target understands are kept,
 * missing required ones come from the target op's example. Null when no valid call can be built.
 */
export function buildAlternative(
  target: IntentTarget,
  raw: Record<string, unknown>,
  check: (spec: ToolSpec, args: Record<string, unknown>) => { args: Record<string, unknown>; ok: boolean },
  fill: (spec: ToolSpec, op: string | null, args: Record<string, unknown>) => Record<string, unknown> | undefined,
): { tool: string; args: Record<string, unknown> } | null {
  const spec = byName.get(target.tool);
  if (!spec) return null;
  const props = fullProperties(spec);
  const source: Record<string, unknown> = {};
  for (const [k, v] of Object.entries(raw)) if (!["op", "kind", "check", "format", "confirm", "page", "preview"].includes(k)) source[k] = v;
  // set_parameters: {parameter:"Mark", value:"D1"} → values {Mark:"D1"}.
  if ("values" in props && source.values === undefined && source.value !== undefined) {
    const nameKey = PARAM_KEYS.find((k) => typeof source[k] === "string");
    if (nameKey) {
      source.values = { [String(source[nameKey])]: source.value };
      delete source[nameKey];
      delete source.value;
    }
  }
  // start+end for a tool that takes points (mep runs, railings): one two-point run.
  if ("points" in props && !("start" in props) && source.points === undefined && source.start !== undefined && source.end !== undefined) {
    source.points = [source.start, source.end];
    delete source.start;
    delete source.end;
  }
  const opSpec = spec.ops[target.op];
  const unsafeToSynthesize =
    opSpec?.meta.kind === "lifecycle" ||
    opSpec?.meta.kind === "code" ||
    Boolean(opSpec?.meta.blast?.some((b) => b !== "create" && b !== "bulk"));
  const norm = normalizeArgs(spec, source);
  const base: Record<string, unknown> = norm.error ? {} : norm.args;
  const args: Record<string, unknown> = { ...(spec.discriminator ? { [spec.discriminator]: target.op } : {}), ...(target.args ?? {}), ...base };
  if (spec.discriminator) args[spec.discriminator] = target.op;
  const first = check(spec, args);
  if (first.ok) return { tool: spec.name, args: order(spec, first.args) };
  // Never synthesize or fall back to catalog examples for destructive/high-impact/lifecycle ops.
  if (unsafeToSynthesize) return null;
  const filled = fill(spec, spec.discriminator ? target.op : "", first.args);
  if (filled) {
    for (const [k, v] of Object.entries(target.args ?? {})) filled[k] = v;
    const second = check(spec, filled);
    if (second.ok) return { tool: spec.name, args: order(spec, second.args) };
  }
  const example = spec.ops[target.op]?.examples.find((e) => Object.entries(target.args ?? {}).every(([k, v]) => JSON.stringify(e[k]) === JSON.stringify(v))) ?? spec.ops[target.op]?.examples[0];
  if (example) {
    const third = check(spec, { ...example });
    if (third.ok) return { tool: spec.name, args: order(spec, third.args) };
  }
  return null;
}

function order(spec: ToolSpec, args: Record<string, unknown>): Record<string, unknown> {
  const d = spec.discriminator;
  if (!d || !(d in args)) return args;
  return { [d]: args[d], ...Object.fromEntries(Object.entries(args).filter(([k]) => k !== d)) };
}

// ------------------------------------------------------------------------------------------------ help search

export interface SearchHit {
  tool: string;
  op: string;
  score: number;
  example?: Record<string, unknown>;
}

function tokens(text: string): string[] {
  return text
    .toLowerCase()
    .replace(/([a-z])([A-Z])/g, "$1 $2")
    .split(/[^a-z0-9]+/)
    .filter((w) => w.length >= 2 && !STOP.has(w));
}

const STOP = new Set(["a", "an", "the", "to", "of", "in", "on", "at", "for", "and", "or", "with", "by", "is", "it", "my", "me", "all", "how", "do", "can", "i", "into", "from", "this", "that", "some", "please", "revit"]);

/** Search tools and ops for an intent ("place a door", "hide walls in view"); best first. */
export function searchOps(query: string, listed: ToolSpec[], limit = 5): SearchHit[] {
  const allowed = new Set(listed.map((t) => t.name));
  const words = tokens(query);
  const whole = canonValue(query).replace(/[^a-z0-9]/g, "");
  const scores = new Map<string, number>();
  const bump = (tool: string, op: string, n: number) => {
    if (!allowed.has(tool)) return;
    const spec = byName.get(tool);
    if (!spec || !(op in spec.ops)) return;
    const key = `${tool}|${op}`;
    scores.set(key, (scores.get(key) ?? 0) + n);
  };
  const intentWords = [whole, ...words, ...words.slice(0, -1).map((w, i) => w + words[i + 1])];
  for (const w of intentWords) {
    for (const f of forms(w)) {
      (INTENTS[f] ?? []).forEach((t, i) => bump(t.tool, t.op, 10 - i * 2));
      if (CATEGORY_WORDS[f]) bump("find_elements", "", 2);
    }
  }
  for (const spec of listed) {
    const toolWords = tokens(spec.name);
    const descWords = new Set(tokens(spec.description));
    for (const op of Object.keys(spec.ops)) {
      const opWords = tokens(op);
      let n = 0;
      for (const w of words) {
        const fs = forms(w);
        if (opWords.some((o) => fs.includes(o) || o === w)) n += 6;
        if (toolWords.some((o) => fs.includes(o) || o === w)) n += 3;
        if (fs.some((f) => descWords.has(f))) n += 1;
        const help = spec.ops[op]!.help;
        if (help && fs.some((f) => help.toLowerCase().includes(f) && f.length >= 4)) n += 1;
      }
      if (n > 0) bump(spec.name, op, n);
    }
  }
  return [...scores.entries()]
    .sort((a, b) => b[1] - a[1])
    .slice(0, limit)
    .map(([key, score]) => {
      const [tool, op] = key.split("|") as [string, string];
      const spec = byName.get(tool)!;
      const example = spec.ops[op]?.examples[0];
      return { tool, op, score, ...(example ? { example } : {}) };
    });
}
