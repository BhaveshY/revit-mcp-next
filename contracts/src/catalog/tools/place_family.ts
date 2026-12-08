// Catalog entry for `place_family` (SPEC Appendix A/B). The advertised part must stay equal to docs/design/SPEC-catalog.mjs
// unless the lead approves a surface change (e2e/budgets.json baseline). Lanes extend examples, help and errors.
import { B, meta, mm, op, P, PTS, S, SA, W, WRITE, WRITE_TAIL } from "../params.js";
import type { ToolSpec } from "../types.js";

const M = meta(WRITE, { blast: ["create"] });

export const tool: ToolSpec = {
  name: "place_family",
  title: "Place family instances",
  description: "Place instances of any loadable family (doors, windows, furniture, fixtures, equipment, generic, detail-free) at points, on hosts or along lines; load .rfa families. Hosts are found automatically when omitted.",
  group: "write",
  annotations: W,
  discriminator: "op",
  profiles: ["core", "compact", "full"],
  properties: {
    type: S("Family type: 'Family: Type', type name, or id."),
    at: P.at,
    points: mm(PTS("Several insertion points [[x,y(,z)],...]: one instance each.")),
    start: P.start,
    end: P.end,
    level: S("Level for z; z of points is height above it."),
    host: S("Host id (wall, floor, ceiling, roof, face). 'auto' (default) finds the nearest valid host."),
    along: S("Position on the host wall: 0-1 fraction (0.5 = middle), '50%', or mm from its start (negative: from its end)."),
    room: S("Room name, number or id: places in that room, or on one of its walls (doors/windows)."),
    wall: S("With room: wall side north|south|east|west|exterior|interior, or a wall id. Default: longest exterior wall."),
    offset: P.offset,
    rotation: P.rotation,
    flip_hand: B("Flip hand."),
    flip_facing: B("Flip facing."),
    allow_pinned: B("Allow a pinned host."),
    path: S("load: .rfa path visible to Revit."),
    symbols: SA("load: only these types. Default all."),
    overwrite: B("load: overwrite existing parameter values. Default false."),
    categories: SA("load: refuse unless the family is one of these categories."),
    sha256: S("load: refuse unless the file hash matches."),
    allow_network: B("load: allow UNC/network paths."),
    ...WRITE_TAIL,
  },
  required: ["op"],
  ops: {
    place: op("type,at/points/start+end/host+along/room", "level,host,along,wall,offset,rotation,flip_hand,flip_facing,allow_pinned", M, [{"op":"place","type":"Single-Flush: 0915 x 2134mm","at":[6000,0],"level":"Level 1"}, {"op":"place","type":"Desk: 1525 x 762mm","points":[[2000,2000],[4000,2000],[6000,2000]],"level":"Level 1","rotation":90}, {"op":"place","type":"Fixed: 0915 x 1220mm","at":[3000,0],"level":"Level 1","offset":900,"flip_facing":true}, {"op":"place","type":"304990","start":[0,0],"end":[4000,0],"level":"Level 1"}, {"op":"place","type":"Single-Flush: 0915 x 2134mm","host":"304601","along":0.5}, {"op":"place","type":"Fixed: 0915 x 1220mm","room":"101","wall":"north","along":"30%","offset":900}, {"op":"place","type":"Desk: 1525 x 762mm","room":"Office"}], { help: "Hosts are found automatically when host is omitted (doors/windows: the nearest wall within 2 m; floor/ceiling/roof-hosted: the host over/under the point). points places one instance per point; z of a point is height above level. Doors/windows: offset is the sill height. Line-based families take start + end, adaptive ones points. No coordinates needed: host + along puts a door/window on that wall (0.5 = middle, '25%', 1200 = mm from the start, -600 = mm from the end). room places in a placed room: doors/windows on its wall (wall = north|south|east|west|exterior|interior or an id; default the longest exterior wall; along default 0.5), other families at the room centre, or 600 mm in from the given wall facing into the room. An unclear wall lists the room's walls with side and id.", errors: ["NOT_FOUND", "INVALID_ARGS", "UNSUPPORTED_OP", "NOT_EDITABLE"] }),
    load: op("path", "symbols,overwrite,categories,sha256,allow_network", meta(M, { blast: [] }), [{"op":"load","path":"C:\\Families\\Door-Double.rfa"}, {"op":"load","path":"C:\\Families\\Door-Double.rfa","symbols":["1830 x 2134mm"],"categories":["Doors"]}], { help: "Absolute local .rfa path (UNC only with allow_network). An already loaded family is reloaded; overwrite also replaces the project's type parameter values. categories/sha256 refuse the file before anything stays loaded.", errors: ["NOT_FOUND", "INVALID_ARGS", "REVIT_REFUSED"] }),
  },
};
